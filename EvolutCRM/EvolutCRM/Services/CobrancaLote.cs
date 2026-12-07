using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using EvolutCRM.Models;

namespace EvolutCRM.Services;

/// <summary>
/// Cobrança automática em lote (Financeiro → Baixa a receber → Cobrança → "Cobrança automática").
/// Mesmo funcionamento do envio automático de boletos (BoletoInterLote.cs):
///
/// Quem tem acesso ao financeiro escolhe o mínimo de dias de atraso e a instância do WhatsApp
/// (Comercial, Suporte…), confere a prévia (um cliente por linha, todos os títulos vencidos dele
/// numa mensagem só) e clica em Iniciar. O lote fica gravado no banco e quem processa é o servidor
/// (BoletoInterLoteBackgroundService): continua com a tela fechada e depois de reiniciar o HELP.
///
/// Regras:
///  - 1 cliente por minuto, só de segunda a sexta, das 08h às 18h (fora disso espera e continua sozinho);
///  - a mensagem é a mesma do botão de cobrança da tela, com multa e juros calculados no dia do envio;
///  - antes de cada cliente confere de novo os títulos: quem pagou depois da prévia é pulado;
///  - sem repetição: o lote envia uma vez para cada cliente da lista e termina. Só cobra de novo quando
///    alguém do financeiro montar e iniciar outro lote;
///  - cliente sem celular válido no cadastro fica de fora;
///  - 3 erros seguidos, instância desconectada ou usuário sem permissão: o lote pausa e mostra o motivo;
///  - um lote de cobrança em andamento (ou pausado) por empresa (independente do lote de boletos);
///  - clientes da lista "não cobrar automático" (dbo.CobrancaLoteExcluido) ficam sempre de fora.
/// Tabelas: dbo.CobrancaLote, dbo.CobrancaLoteItem e dbo.CobrancaLoteExcluido (criadas automaticamente).
/// </summary>
public sealed partial class BoletoInterService
{
    private const int CobrancaMaxErrosSeguidos = 3;
    private static volatile bool _tabelasCobrancaOk;
    private static readonly CultureInfo CobrancaBr = CultureInfo.GetCultureInfo("pt-BR");

    private sealed class TituloCobrancaRow
    {
        public int Codigo { get; set; }
        public int CodCliente { get; set; }
        public string Nome { get; set; } = "";
        public string Celular { get; set; } = "";
        public decimal Valor { get; set; }
        public DateTime DataMovimento { get; set; }
        public DateTime DataVencimento { get; set; }
        /// <summary>Cadastro do cliente: S = paga por boleto; qualquer outro = PIX.</summary>
        public string EmiteBoleto { get; set; } = "N";
        public bool TemBoletoPdf { get; set; }
    }

    private static bool ClienteBoleto(TituloCobrancaRow r) => (r.EmiteBoleto ?? "").Trim().Equals("S", StringComparison.OrdinalIgnoreCase);

    // Mesmos títulos da tela de cobrança (BxClienteService.ListarClientesCobrancaAsync), com o mínimo de dias de atraso
    private const string SqlTitulosCobranca = """
        SELECT rec.Codigo, rec.CodCliente,
               ISNULL(NULLIF(LTRIM(RTRIM(cli.Apelido)), ''), ISNULL(rec.NomeCliente, '')) AS Nome,
               ISNULL(cli.Celular, '') AS Celular,
               ISNULL(rec.Valor, 0) AS Valor,
               ISNULL(rec.DataMovimento, rec.DataVencimento) AS DataMovimento,
               rec.DataVencimento,
               ISNULL(cli.EmiteBoleto, 'N') AS EmiteBoleto,
               CAST(CASE WHEN DATALENGTH(rec.BoletoPdf) > 0 THEN 1 ELSE 0 END AS bit) AS TemBoletoPdf
        FROM ContaReceber rec
        INNER JOIN Cliente cli ON rec.CodCliente = cli.Codigo AND rec.CodEmp = cli.CodEmp
        WHERE rec.CodEmp = @Empresa
          AND rec.TipoPagamento = 'CRD'
          AND rec.DataVencimento <= GETDATE()
          AND rec.DataPagamento IS NULL
          AND rec.ValorPago IS NULL
          AND DATEDIFF(DAY, rec.DataVencimento, CAST(GETDATE() AS date)) >= @Dias
          AND (@Cliente = 0 OR rec.CodCliente = @Cliente)
        ORDER BY rec.CodCliente, rec.DataVencimento
        """;

    /// <summary>
    /// Mensagem de cobrança — o mesmo texto do botão "Cobrança" da tela Baixa a receber,
    /// com multa e juros do dia (RegraAtraso).
    /// </summary>
    public static string MontarMensagemCobranca(string nome, IEnumerable<CobrancaTituloDto> titulos, string? pagamento = null)
    {
        var lista = titulos.OrderBy(t => t.DataVencimento).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Olá, {nome} tudo bem?");
        sb.AppendLine("Ainda não identificamos o pagamento dos títulos a seguir:");
        sb.AppendLine();
        foreach (var t in lista)
            sb.AppendLine($"Valor: {t.ValorComJuros.ToString("C", CobrancaBr)} | " +
                          $"Vencimento: {t.DataVencimento:dd/MM/yyyy} | {t.DiasAtraso} dia(s) em atraso");
        sb.AppendLine();
        sb.AppendLine($"Total: {lista.Sum(t => t.ValorComJuros).ToString("C", CobrancaBr)}");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(pagamento))
        {
            sb.AppendLine(pagamento.Trim());
            sb.AppendLine();
        }
        sb.AppendLine("Qualquer dúvida, estou à disposição!");
        return sb.ToString().TrimEnd();
    }

    private static List<CobrancaTituloDto> ParaDto(IEnumerable<TituloCobrancaRow> rows) => rows
        .Select(r => new CobrancaTituloDto
        {
            Codigo = r.Codigo, Valor = r.Valor, DataMovimento = r.DataMovimento, DataVencimento = r.DataVencimento
        }).ToList();

    // ───────────── tela ─────────────

    /// <summary>Quem a cobrança automática cobraria hoje (um cliente por linha). Não grava nada.</summary>
    public async Task<List<CobrancaLotePrevia>> PreverCobrancaAsync(int diasMinimos)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        return await PreverCobrancaInternoAsync(ctx.Empresa, Math.Clamp(diasMinimos, 0, 3650));
    }

    private async Task<List<CobrancaLotePrevia>> PreverCobrancaInternoAsync(int empresa, int diasMinimos)
    {
        await using var conn = Conexao();
        var titulos = (await conn.QueryAsync<TituloCobrancaRow>(SqlTitulosCobranca,
            new { Empresa = empresa, Dias = diasMinimos, Cliente = 0 })).ToList();
        if (titulos.Select(t => t.CodCliente).Distinct().Count() > 500)
            throw new InvalidOperationException("São mais de 500 clientes para cobrar. Aumente o mínimo de dias de atraso.");
        var naLista = (await conn.QueryAsync<int>(
            "SELECT CodCliente FROM dbo.CobrancaLoteExcluido WHERE CodEmp = @Empresa;", new { Empresa = empresa })).ToHashSet();

        var previa = new List<CobrancaLotePrevia>();
        foreach (var g in titulos.GroupBy(t => t.CodCliente))
        {
            var primeiro = g.First();
            var dtos = ParaDto(g);
            var p = new CobrancaLotePrevia
            {
                CodCliente = g.Key,
                Cliente = primeiro.Nome.Trim(),
                Titulos = dtos.Count,
                Valor = dtos.Sum(t => t.ValorComJuros),
                MaiorAtraso = dtos.Max(t => t.DiasAtraso),
                Mensagem = MontarMensagemCobranca(primeiro.Nome.Trim(), dtos),
                ClienteNaLista = naLista.Contains(g.Key),
                Acao = "ENVIAR",
                FormaPagamento = ClienteBoleto(primeiro) ? "BOLETO" : "PIX",
                BoletosComPdf = g.Count(t => t.TemBoletoPdf)
            };
            var celular = CelularWhatsApp(primeiro.Celular);
            if (p.ClienteNaLista) (p.Acao, p.Motivo) = ("PULAR", "Cliente na lista de não cobrar automático");
            else if (celular is null) (p.Acao, p.Motivo) = ("PULAR", "Sem celular válido no cadastro do cliente");
            else p.Telefone = celular;
            previa.Add(p);
        }
        return previa.OrderByDescending(p => p.Acao == "ENVIAR").ThenByDescending(p => p.MaiorAtraso).ThenBy(p => p.Cliente).ToList();
    }

    /// <summary>Grava o lote e os clientes. Quem envia é o servidor, 1 cliente por minuto.</summary>
    /// <param name="selecionados">Clientes marcados na prévia (null = todos que podem entrar).</param>
    /// <param name="comPagamento">Envia junto o link PIX (clientes PIX) ou o PDF do boleto (clientes boleto).</param>
    public async Task<int> IniciarCobrancaAsync(int diasMinimos, int instancia, IReadOnlyCollection<int>? selecionados = null,
        bool comPagamento = false)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        diasMinimos = Math.Clamp(diasMinimos, 0, 3650);
        // Refaz a prévia aqui (não confia na lista da tela, que pode estar desatualizada)
        var fazer = (await PreverCobrancaInternoAsync(ctx.Empresa, diasMinimos))
            .Where(p => p.Acao == "ENVIAR" && (selecionados is null || selecionados.Contains(p.CodCliente))).ToList();
        if (fazer.Count == 0) throw new InvalidOperationException("Nenhum cliente para cobrar com esse filtro.");

        await using var conn = Conexao();
        await conn.OpenAsync();
        if (!await InstanciaConectadaAsync(conn, ctx.Empresa, instancia))
            throw new InvalidOperationException("Selecione uma instância do WhatsApp conectada.");
        if (comPagamento && fazer.Any(p => p.FormaPagamento == "PIX")
            && string.IsNullOrWhiteSpace((await ConfigMercadoPagoAsync(conn, ctx.Empresa)).Token))
            throw new InvalidOperationException("Para mandar o link PIX, configure o Mercado Pago no cadastro (o mesmo do botão Gerar Link PIX).");

        int lote;
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var andamento = await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.CobrancaLote WITH (UPDLOCK, HOLDLOCK)
                WHERE CodEmp = @Empresa AND Status IN ('ATIVO', 'PAUSADO');
                """, new { ctx.Empresa }, tx);
            if (andamento > 0)
                throw new InvalidOperationException("Já existe uma cobrança automática em andamento ou pausada. Continue ou cancele antes de iniciar outra.");
            lote = await conn.ExecuteScalarAsync<int>("""
                INSERT INTO dbo.CobrancaLote (CodEmp, NomeEmpresa, Usuario, Instancia, DiasMinimo, ComPagamento, Status, ProximoEm)
                OUTPUT INSERTED.Codigo
                VALUES (@Empresa, @NomeEmpresa, @Usuario, @Instancia, @Dias, @ComPagamento, 'ATIVO', GETDATE());
                """, new { ctx.Empresa, NomeEmpresa = ctx.NomeEmpresa ?? "", ctx.Usuario, Instancia = instancia, Dias = diasMinimos,
                    ComPagamento = comPagamento }, tx);
            await conn.ExecuteAsync("""
                INSERT INTO dbo.CobrancaLoteItem (CodLote, Ordem, CodCliente, Cliente, Telefone, Titulos, Valor, Status)
                VALUES (@Lote, @Ordem, @CodCliente, @Cliente, @Telefone, @Titulos, @Valor, 'PENDENTE');
                """, fazer.Select((p, i) => new { Lote = lote, Ordem = i + 1, p.CodCliente,
                    Cliente = Corta(p.Cliente, 200), p.Telefone, p.Titulos, p.Valor }), tx);
            await tx.CommitAsync();
        }
        await LogAsync(ctx, "COBRANCA_LOTE", $"Cobrança automática {lote} iniciada; atraso mínimo {diasMinimos} dia(s); "
            + $"{fazer.Count} clientes; total {fazer.Sum(p => p.Valor).ToString("C", CobrancaBr)}; instância {instancia}"
            + (comPagamento ? "; com link PIX / boleto." : "."));
        return lote;
    }

    /// <summary>Última cobrança automática da empresa (em andamento, pausada ou a última que terminou), com os clientes.</summary>
    public async Task<CobrancaLote?> ObterCobrancaAtualAsync()
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        await using var conn = Conexao();
        var lote = await conn.QuerySingleOrDefaultAsync<CobrancaLote>("""
            SELECT TOP (1) l.Codigo, l.Status, ISNULL(l.Motivo, '') Motivo, l.Usuario,
              ISNULL(w.Nome, CAST(l.Instancia AS varchar(20))) Instancia, l.DiasMinimo, ISNULL(l.ComPagamento, 0) ComPagamento,
              l.CriadoEm, l.ProximoEm
            FROM dbo.CobrancaLote l
            LEFT JOIN WhatsAppInstancia w ON w.Codigo = l.Instancia AND w.CodEmp = l.CodEmp
            WHERE l.CodEmp = @Empresa
            ORDER BY l.Codigo DESC;
            """, new { ctx.Empresa });
        if (lote is null) return null;
        lote.Itens = (await conn.QueryAsync<CobrancaLoteItem>("""
            SELECT CodCliente, Cliente, Telefone, Titulos, Valor, Status, ISNULL(Mensagem, '') Mensagem, ProcessadoEm
            FROM dbo.CobrancaLoteItem WHERE CodLote = @Lote ORDER BY Ordem;
            """, new { Lote = lote.Codigo })).ToList();
        return lote;
    }

    public async Task PausarCobrancaAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.CobrancaLote SET Status = 'PAUSADO', Motivo = @Motivo, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'ATIVO';
            """, new { Lote = lote, ctx.Empresa, Motivo = $"Pausado por {ctx.Usuario} em {DateTime.Now:dd/MM/yyyy HH:mm}." });
        if (n != 1) throw new InvalidOperationException("A cobrança não está mais em andamento. Atualize a tela.");
        await LogAsync(ctx, "COBRANCA_LOTE", $"Cobrança automática {lote} pausada.");
    }

    /// <summary>Continua uma cobrança pausada. Quem continua passa a ser o responsável pelos próximos envios.</summary>
    public async Task ContinuarCobrancaAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var instancia = await conn.ExecuteScalarAsync<int?>("""
            SELECT Instancia FROM dbo.CobrancaLote WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'PAUSADO';
            """, new { Lote = lote, ctx.Empresa })
            ?? throw new InvalidOperationException("A cobrança não está pausada. Atualize a tela.");
        if (!await InstanciaConectadaAsync(conn, ctx.Empresa, instancia))
            throw new InvalidOperationException("A instância do WhatsApp desta cobrança está desconectada. Reconecte antes de continuar.");
        await conn.ExecuteAsync("""
            UPDATE dbo.CobrancaLote SET Status = 'ATIVO', Motivo = NULL, ErrosSeguidos = 0, ProximoEm = GETDATE(),
              Usuario = @Usuario, NomeEmpresa = @NomeEmpresa, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'PAUSADO';
            """, new { Lote = lote, ctx.Empresa, ctx.Usuario, NomeEmpresa = ctx.NomeEmpresa ?? "" });
        await LogAsync(ctx, "COBRANCA_LOTE", $"Cobrança automática {lote} continuada.");
    }

    public async Task CancelarCobrancaAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.CobrancaLote SET Status = 'CANCELADO', ProximoEm = NULL, AtualizadoEm = GETDATE(), Motivo = @Motivo
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status IN ('ATIVO', 'PAUSADO');
            """, new { Lote = lote, ctx.Empresa, Motivo = $"Cancelado por {ctx.Usuario} em {DateTime.Now:dd/MM/yyyy HH:mm}." });
        if (n != 1) throw new InvalidOperationException("A cobrança já terminou ou foi cancelada. Atualize a tela.");
        await conn.ExecuteAsync("""
            UPDATE dbo.CobrancaLoteItem SET Status = 'CANCELADO', Mensagem = N'Cobrança cancelada antes deste cliente.'
            WHERE CodLote = @Lote AND Status = 'PENDENTE';
            """, new { Lote = lote });
        await LogAsync(ctx, "COBRANCA_LOTE", $"Cobrança automática {lote} cancelada.");
    }

    // ───────────── lista de clientes que não entram na cobrança automática ─────────────

    public async Task<List<BoletoClienteExcluido>> ListarClientesForaCobrancaAsync()
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        await using var conn = Conexao();
        return (await conn.QueryAsync<BoletoClienteExcluido>("""
            SELECT e.CodCliente, COALESCE(NULLIF(c.Nome, ''), e.Nome) Nome, e.Usuario, e.CriadoEm
            FROM dbo.CobrancaLoteExcluido e
            LEFT JOIN Cliente c ON c.Codigo = e.CodCliente AND c.CodEmp = e.CodEmp
            WHERE e.CodEmp = @Empresa
            ORDER BY COALESCE(NULLIF(c.Nome, ''), e.Nome);
            """, new { ctx.Empresa })).ToList();
    }

    /// <summary>Clientes ativos da empresa, para colocar na lista (nome, apelido, código ou CPF/CNPJ).</summary>
    public async Task<List<BoletoClienteBusca>> BuscarClientesCobrancaAsync(string termo)
    {
        var ctx = await AutorizarAsync();
        termo = (termo ?? "").Trim();
        if (termo.Length < 2) return new();
        var digitos = SomenteNumeros(termo);
        await using var conn = Conexao();
        return (await conn.QueryAsync<BoletoClienteBusca>("""
            SELECT TOP (15) c.Codigo, ISNULL(c.Nome, '') Nome, ISNULL(c.CPF, '') Documento
            FROM Cliente c
            WHERE c.CodEmp = @Empresa AND ISNULL(c.Inativo, 'N') = 'N'
              AND (c.Nome LIKE @Termo OR c.Apelido LIKE @Termo OR CAST(c.Codigo AS varchar(20)) = @Busca
                OR (LEN(@Digitos) >= 5 AND REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(c.CPF, ''), '.', ''), '-', ''), '/', ''), ' ', '') LIKE @Digitos + '%'))
            ORDER BY CASE WHEN CAST(c.Codigo AS varchar(20)) = @Busca THEN 0 ELSE 1 END, c.Nome;
            """, new { ctx.Empresa, Termo = "%" + termo + "%", Busca = termo, Digitos = digitos })).ToList();
    }

    public async Task AdicionarClienteForaCobrancaAsync(int codCliente)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        await using var conn = Conexao();
        var nome = await conn.ExecuteScalarAsync<string?>(
            "SELECT Nome FROM Cliente WHERE Codigo = @Cliente AND CodEmp = @Empresa;", new { Cliente = codCliente, ctx.Empresa })
            ?? throw new InvalidOperationException("Cliente não encontrado na empresa atual.");
        await conn.ExecuteAsync("""
            IF NOT EXISTS (SELECT 1 FROM dbo.CobrancaLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente)
                INSERT INTO dbo.CobrancaLoteExcluido (CodEmp, CodCliente, Nome, Usuario) VALUES (@Empresa, @Cliente, @Nome, @Usuario);
            """, new { ctx.Empresa, Cliente = codCliente, Nome = Corta(nome, 200), ctx.Usuario });
        await LogAsync(ctx, "COBRANCA_LISTA_FORA", $"Cliente {codCliente} ({Corta(nome, 120)}) colocado na lista de não cobrar automático.");
    }

    public async Task RemoverClienteForaCobrancaAsync(int codCliente)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasCobrancaAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("DELETE FROM dbo.CobrancaLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente;",
            new { ctx.Empresa, Cliente = codCliente });
        if (n > 0) await LogAsync(ctx, "COBRANCA_LISTA_FORA", $"Cliente {codCliente} tirado da lista de não cobrar automático.");
    }

    // ───────────── servidor (BoletoInterLoteBackgroundService) ─────────────

    private sealed class CobrancaLoteExec
    {
        public int Codigo { get; set; }
        public int CodEmp { get; set; }
        public string NomeEmpresa { get; set; } = "";
        public string Usuario { get; set; } = "";
        public int Instancia { get; set; }
        public int DiasMinimo { get; set; }
        public bool ComPagamento { get; set; }
    }

    private sealed class CobrancaItemExec
    {
        public int Codigo { get; set; }
        public int CodCliente { get; set; }
        public string Cliente { get; set; } = "";
        public string Telefone { get; set; } = "";
        public string Status { get; set; } = "";
    }

    /// <summary>Chamado pelo serviço em segundo plano. Envia no máximo 1 cliente por lote por minuto.</summary>
    internal async Task ProcessarCobrancasAsync(CancellationToken ct)
    {
        if (!HorarioDoLote(DateTime.Now)) return;
        await GarantirTabelasCobrancaAsync();
        List<CobrancaLoteExec> lotes;
        await using (var conn = Conexao())
            lotes = (await conn.QueryAsync<CobrancaLoteExec>("""
                SELECT Codigo, CodEmp, NomeEmpresa, Usuario, Instancia, DiasMinimo, ISNULL(ComPagamento, 0) ComPagamento
                FROM dbo.CobrancaLote
                WHERE Status = 'ATIVO' AND (ProximoEm IS NULL OR ProximoEm <= GETDATE());
                """)).ToList();
        foreach (var lote in lotes)
        {
            ct.ThrowIfCancellationRequested();
            try { await ProcessarCobrancaAsync(lote, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Falha ao processar a cobrança automática {Lote}.", lote.Codigo); }
        }
    }

    private async Task ProcessarCobrancaAsync(CobrancaLoteExec l, CancellationToken ct)
    {
        // Trava do lote: se houver mais de um processo do HELP no servidor, só um cuida de cada lote.
        await using var trava = Conexao();
        await trava.OpenAsync(ct);
        var recurso = $"HELP:COBRANCA_LOTE:{l.Codigo}";
        var status = await trava.QuerySingleAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=@Recurso, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0;
            SELECT @r;
            """, new { Recurso = recurso });
        if (status < 0) return;
        try
        {
            var ctx = new Contexto(l.CodEmp, l.Usuario, l.NomeEmpresa);
            await using var conn = Conexao();
            await conn.OpenAsync(ct);

            if (!await TemPermissaoFinanceiroAsync(conn, l.CodEmp, l.Usuario))
            {
                await PausarCobrancaPeloSistemaAsync(conn, ctx, l.Codigo,
                    $"{l.Usuario}, que iniciou a cobrança, não tem mais permissão no financeiro. Outro usuário pode clicar em Continuar.");
                return;
            }
            if (!await InstanciaConectadaAsync(conn, l.CodEmp, l.Instancia))
            {
                await PausarCobrancaPeloSistemaAsync(conn, ctx, l.Codigo,
                    "A instância do WhatsApp desta cobrança está desconectada. Reconecte e clique em Continuar.");
                return;
            }
            await TratarCobrancasInterrompidasAsync(conn, l.Codigo);

            // Os pulados (pagou, saiu do cadastro…) não gastam o minuto: segue para o próximo.
            for (int passo = 0; passo < 50; passo++)
            {
                ct.ThrowIfCancellationRequested();
                if (!HorarioDoLote(DateTime.Now)) return;
                var situacao = await conn.ExecuteScalarAsync<string>(
                    "SELECT Status FROM dbo.CobrancaLote WHERE Codigo = @Lote;", new { Lote = l.Codigo });
                if (situacao != "ATIVO") return;

                var item = await conn.QueryFirstOrDefaultAsync<CobrancaItemExec>("""
                    SELECT TOP (1) Codigo, CodCliente, Cliente, Telefone, Status
                    FROM dbo.CobrancaLoteItem
                    WHERE CodLote = @Lote AND Status = 'PENDENTE'
                    ORDER BY Ordem;
                    """, new { Lote = l.Codigo });
                if (item is null)
                {
                    var fechou = await conn.ExecuteAsync("""
                        UPDATE dbo.CobrancaLote SET Status = 'CONCLUIDO', ProximoEm = NULL, Motivo = NULL, AtualizadoEm = GETDATE()
                        WHERE Codigo = @Lote AND Status = 'ATIVO';
                        """, new { Lote = l.Codigo });
                    if (fechou == 1) await LogAsync(ctx, "COBRANCA_LOTE", $"Cobrança automática {l.Codigo} concluída.");
                    return;
                }

                var reservado = await conn.ExecuteAsync("""
                    UPDATE dbo.CobrancaLoteItem SET Status = 'PROCESSANDO', Tentativas = Tentativas + 1
                    WHERE Codigo = @Item AND Status = 'PENDENTE';
                    """, new { Item = item.Codigo });
                if (reservado != 1) continue;

                var r = await ProcessarItemCobrancaAsync(conn, ctx, l, item);
                await conn.ExecuteAsync("""
                    UPDATE dbo.CobrancaLoteItem
                    SET Status = @Status, Mensagem = @Mensagem, ProcessadoEm = GETDATE(),
                        Titulos = ISNULL(@Titulos, Titulos), Valor = ISNULL(@Valor, Valor)
                    WHERE Codigo = @Item;
                    """, new { r.Status, Mensagem = Corta(r.Mensagem, 500), r.Titulos, r.Valor, Item = item.Codigo });

                if (r.Falha)
                {
                    var erros = await conn.ExecuteScalarAsync<int>("""
                        UPDATE dbo.CobrancaLote SET ErrosSeguidos = ErrosSeguidos + 1, AtualizadoEm = GETDATE()
                        OUTPUT INSERTED.ErrosSeguidos WHERE Codigo = @Lote;
                        """, new { Lote = l.Codigo });
                    if (erros >= CobrancaMaxErrosSeguidos)
                    {
                        await PausarCobrancaPeloSistemaAsync(conn, ctx, l.Codigo,
                            $"Pausado depois de {erros} erros seguidos. Último ({item.Cliente}): {r.Mensagem} Confira antes de clicar em Continuar.");
                        return;
                    }
                }
                else if (r.Status == "ENVIADO")
                    await conn.ExecuteAsync("UPDATE dbo.CobrancaLote SET ErrosSeguidos = 0 WHERE Codigo = @Lote;", new { Lote = l.Codigo });

                if (r.UsouMinuto)
                {
                    await conn.ExecuteAsync("""
                        UPDATE dbo.CobrancaLote SET ProximoEm = DATEADD(MINUTE, 1, GETDATE()), AtualizadoEm = GETDATE()
                        WHERE Codigo = @Lote;
                        """, new { Lote = l.Codigo });
                    return;
                }
            }
        }
        finally
        {
            try { await trava.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource=@Recurso, @LockOwner='Session';", new { Recurso = recurso }); }
            catch (Exception) { SqlConnection.ClearPool(trava); }
        }
    }

    private sealed record ResultadoCobranca(string Status, string Mensagem, bool UsouMinuto, bool Falha,
        int? Titulos = null, decimal? Valor = null);

    private async Task<ResultadoCobranca> ProcessarItemCobrancaAsync(SqlConnection conn, Contexto ctx, CobrancaLoteExec l, CobrancaItemExec item)
    {
        try
        {
            // Confere de novo: o cliente pode ter pago (ou entrado na lista) depois da prévia
            if (await conn.ExecuteScalarAsync<int>("""
                    SELECT COUNT(*) FROM dbo.CobrancaLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente;
                    """, new { ctx.Empresa, Cliente = item.CodCliente }) > 0)
                return new("PULADO", "Cliente colocado na lista de não cobrar automático.", false, false);

            var rows = (await conn.QueryAsync<TituloCobrancaRow>(SqlTitulosCobranca,
                new { ctx.Empresa, Dias = l.DiasMinimo, Cliente = item.CodCliente })).ToList();
            if (rows.Count == 0)
                return new("PULADO", "Sem títulos vencidos em aberto (pago depois da prévia).", false, false, 0, 0m);

            var telefone = CelularWhatsApp(rows[0].Celular) ?? CelularWhatsApp(item.Telefone);
            if (telefone is null)
                return new("PULADO", "Sem celular válido no cadastro do cliente.", false, false);

            var dtos = ParaDto(rows);
            var total = dtos.Sum(t => t.ValorComJuros);

            // Forma de pagamento junto (opção marcada ao iniciar): link PIX ou PDF dos boletos
            string? pagamento = null, nota = "";
            var boletos = new List<int>();
            if (l.ComPagamento)
            {
                if (ClienteBoleto(rows[0]))
                {
                    boletos = rows.Where(r => r.TemBoletoPdf).OrderBy(r => r.DataVencimento).Select(r => r.Codigo).ToList();
                    var semPdf = rows.Count - boletos.Count;
                    if (boletos.Count > 0)
                        pagamento = boletos.Count == 1 ? "Segue o boleto para pagamento." : "Seguem os boletos para pagamento.";
                    if (semPdf > 0) nota += $" · {semPdf} título(s) sem boleto emitido no HELP";
                }
                else
                {
                    var (url, erro) = await GerarLinkPixCobrancaAsync(conn, ctx.Empresa, rows[0].Nome.Trim(), total, rows.Select(r => r.Codigo));
                    if (url != null)
                    {
                        pagamento = $"Para pagar via PIX, é só acessar o link abaixo (válido por 24 horas):\n{url}";
                        nota += " · com link PIX";
                    }
                    else nota += " · sem link PIX (" + erro + ")";
                }
            }
            var texto = MontarMensagemCobranca(rows[0].Nome.Trim(), dtos, pagamento);

            var numero = await EnviarTextoInternoAsync(ctx.Empresa, l.Instancia, telefone, texto);
            await LogAsync(ctx, "WHATSAPP_COBRANCA",
                $"Cliente {item.CodCliente}; lote {l.Codigo}; {dtos.Count} título(s); total {total.ToString("C", CobrancaBr)}; "
                + $"enviado para {numero} pela instância {l.Instancia} (cobrança automática){nota}.");

            // Os PDFs vão depois do texto, um por título (mesmo envio do botão do boleto)
            int enviados = 0, falhas = 0;
            foreach (var titulo in boletos)
            {
                try
                {
                    await Task.Delay(1500);
                    await EnviarWhatsAppInternoAsync(ctx, titulo, l.Instancia, telefone, null);
                    enviados++;
                }
                catch (Exception ex)
                {
                    falhas++;
                    logger.LogWarning(ex, "Cobrança {Lote}: boleto do título {Titulo} não foi enviado.", l.Codigo, titulo);
                }
            }
            if (boletos.Count > 0)
                nota += $" · {enviados} boleto(s) enviado(s)" + (falhas > 0 ? $", {falhas} com erro (envie pela tela)" : "");

            return new("ENVIADO", $"{dtos.Count} título(s) · {total.ToString("C", CobrancaBr)} · enviado para {numero}{nota}.",
                true, false, dtos.Count, total);
        }
        catch (Exception ex)
        {
            if (ex is not (InvalidOperationException or UnauthorizedAccessException))
                logger.LogWarning(ex, "Cobrança {Lote}: falha no cliente {Cliente}.", l.Codigo, item.CodCliente);
            var motivo = ex is InvalidOperationException or UnauthorizedAccessException ? ex.Message
                : ex is HttpRequestException or TaskCanceledException
                    ? "Sem resposta da integração do WhatsApp. Confira a conversa antes de cobrar de novo."
                    : "Erro inesperado: " + ex.Message;
            return new("ERRO", motivo, true, true);
        }
    }

    /// <summary>
    /// Cliente que ficou "processando" (o HELP reiniciou no meio). Não repete às cegas:
    /// se o envio chegou a ser registrado no log, marca como enviado; senão, deixa para conferir.
    /// </summary>
    private static async Task TratarCobrancasInterrompidasAsync(SqlConnection conn, int lote)
    {
        var presos = (await conn.QueryAsync<CobrancaItemExec>("""
            SELECT i.Codigo, i.CodCliente, i.Cliente, i.Telefone, i.Status
            FROM dbo.CobrancaLoteItem i WHERE i.CodLote = @Lote AND i.Status = 'PROCESSANDO';
            """, new { Lote = lote })).ToList();
        foreach (var p in presos)
        {
            var enviado = await conn.ExecuteScalarAsync<bool>("""
                SELECT CAST(CASE WHEN EXISTS (
                  SELECT 1 FROM ParametrosHelp h
                  INNER JOIN dbo.CobrancaLote l ON l.Codigo = @Lote AND h.CodEmp = l.CodEmp
                  WHERE h.Tipo = 'LOG_FINANCEIRO' AND h.Titulo = 'WHATSAPP_COBRANCA'
                    AND CAST(h.Detalhe AS nvarchar(400)) LIKE @Prefixo) THEN 1 ELSE 0 END AS bit);
                """, new { Lote = lote, Prefixo = $"Cliente {p.CodCliente}; lote {lote};%" });
            await conn.ExecuteAsync("""
                UPDATE dbo.CobrancaLoteItem SET Status = @Status, Mensagem = @Mensagem, ProcessadoEm = GETDATE()
                WHERE Codigo = @Item AND Status = 'PROCESSANDO';
                """, new { Item = p.Codigo, Status = enviado ? "ENVIADO" : "ERRO",
                    Mensagem = enviado ? "Enviado por WhatsApp (confirmado depois de reiniciar o HELP)."
                        : "Interrompido no meio (o HELP reiniciou). Confira no WhatsApp se o cliente recebeu antes de cobrar de novo." });
        }
    }

    private async Task PausarCobrancaPeloSistemaAsync(SqlConnection conn, Contexto ctx, int lote, string motivo)
    {
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.CobrancaLote SET Status = 'PAUSADO', Motivo = @Motivo, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND Status = 'ATIVO';
            """, new { Lote = lote, Motivo = Corta(motivo, 500) });
        if (n == 1) await LogAsync(ctx, "COBRANCA_LOTE", Corta($"Cobrança automática {lote} pausada automaticamente: {motivo}", 900));
    }

    // ───────────── link PIX (Mercado Pago, o mesmo do botão "Gerar Link PIX" da Baixa a receber) ─────────────

    private static async Task<(string Email, string Cpf, string Token)> ConfigMercadoPagoAsync(SqlConnection conn, int empresa) =>
        await conn.QueryFirstOrDefaultAsync<(string Email, string Cpf, string Token)>("""
            SELECT TOP 1 ISNULL(EmailMercadoPago, ''), ISNULL(CPFMercadoPago, ''), LTRIM(RTRIM(ISNULL(TokenMercadoPago, '')))
            FROM Cliente
            WHERE CodEmp = @Empresa AND TipoCliente = 'PIX' AND TipoPIX = 'MercadoPago';
            """, new { Empresa = empresa });

    /// <summary>Gera a cobrança PIX no Mercado Pago (vale 24 h) e devolve o link de pagamento.</summary>
    private async Task<(string? Url, string Erro)> GerarLinkPixCobrancaAsync(SqlConnection conn, int empresa, string nome,
        decimal valor, IEnumerable<int> titulos)
    {
        var cfg = await ConfigMercadoPagoAsync(conn, empresa);
        if (string.IsNullOrWhiteSpace(cfg.Token)) return (null, "Mercado Pago não configurado");
        try
        {
            var request = new MercadoPago.Client.Payment.PaymentCreateRequest
            {
                TransactionAmount = Math.Round(valor, 2),
                Description = Corta($"Mensalidade cliente: {nome} Títulos: {string.Join(", ", titulos)}", 250),
                PaymentMethodId = "pix",
                DateOfExpiration = DateTime.Now.AddHours(24),
                Payer = new MercadoPago.Client.Payment.PaymentPayerRequest
                {
                    Email = cfg.Email,
                    FirstName = nome,
                    LastName = "Cliente",
                    Identification = new MercadoPago.Client.Common.IdentificationRequest
                    {
                        Type = "CPF",
                        Number = new string((cfg.Cpf ?? "").Where(char.IsDigit).ToArray())
                    }
                }
            };
            // Token por requisição (não mexe na configuração global usada pela tela)
            var payment = await new MercadoPago.Client.Payment.PaymentClient()
                .CreateAsync(request, new MercadoPago.Client.RequestOptions { AccessToken = cfg.Token });
            var url = payment?.PointOfInteraction?.TransactionData?.TicketUrl;
            return string.IsNullOrWhiteSpace(url) ? (null, "o Mercado Pago não devolveu o link") : (url, "");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cobrança automática: falha ao gerar o link PIX.");
            return (null, Corta(ex.Message, 150));
        }
    }

    /// <summary>
    /// Mensagem de texto pela instância (mesma integração do botão de cobrança da tela), sem usuário logado:
    /// usado pelo servidor na cobrança automática. Retorna o número que recebeu.
    /// </summary>
    private async Task<string> EnviarTextoInternoAsync(int empresa, int instancia, string telefone, string mensagem)
    {
        var texto = (mensagem ?? "").Trim();
        if (texto.Length == 0) throw new InvalidOperationException("A mensagem está vazia.");
        if (texto.Length > 4000) throw new InvalidOperationException("Mensagem muito longa (máximo 4000 caracteres).");
        var numero = NumeroWhatsApp(telefone);

        await using (var conn = Conexao())
        {
            if (!await InstanciaConectadaAsync(conn, empresa, instancia))
                throw new InvalidOperationException("A instância do WhatsApp está desconectada.");
        }

        using var client = httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(60);
        var baseUrl = configuration["BoletoInter:WhatsAppBaseUrl"] ?? "http://localhost:3333";
        using var response = await client.PostAsJsonAsync(baseUrl.TrimEnd('/') + "/enviar-mensagem", new
        {
            contact_phone_number = numero, message_body = texto, cod_instancia = instancia
        });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Envio sem confirmação (HTTP {(int)response.StatusCode}). Confira o WhatsApp antes de cobrar de novo.");
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var sucesso = result.RootElement.EnumerateObject().FirstOrDefault(
            p => p.Name.Equals("sucesso", StringComparison.OrdinalIgnoreCase)).Value;
        if (sucesso.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("A integração WhatsApp não confirmou o envio. Confira a conversa antes de cobrar de novo.");
        return numero;
    }

    private async Task GarantirTabelasCobrancaAsync()
    {
        if (_tabelasCobrancaOk) return;
        await using var conn = Conexao();
        await conn.ExecuteAsync("""
            IF OBJECT_ID('dbo.CobrancaLote', 'U') IS NULL
            CREATE TABLE dbo.CobrancaLote
            (
                Codigo        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CobrancaLote PRIMARY KEY,
                CodEmp        INT           NOT NULL,
                NomeEmpresa   NVARCHAR(200) NOT NULL CONSTRAINT DF_CobrancaLote_NomeEmp DEFAULT (N''),
                Usuario       NVARCHAR(100) NOT NULL,          -- quem iniciou (ou continuou)
                Instancia     INT           NOT NULL,          -- WhatsAppInstancia (Comercial, Suporte...)
                DiasMinimo    INT           NOT NULL,          -- mínimo de dias de atraso escolhido
                Status        VARCHAR(20)   NOT NULL,          -- ATIVO, PAUSADO, CANCELADO, CONCLUIDO
                Motivo        NVARCHAR(500) NULL,
                ErrosSeguidos INT           NOT NULL CONSTRAINT DF_CobrancaLote_Erros DEFAULT (0),
                CriadoEm      DATETIME      NOT NULL CONSTRAINT DF_CobrancaLote_Criado DEFAULT (GETDATE()),
                AtualizadoEm  DATETIME      NOT NULL CONSTRAINT DF_CobrancaLote_Atual DEFAULT (GETDATE()),
                ProximoEm     DATETIME      NULL
            );
            IF COL_LENGTH('dbo.CobrancaLote', 'ComPagamento') IS NULL
                ALTER TABLE dbo.CobrancaLote ADD ComPagamento BIT NOT NULL CONSTRAINT DF_CobrancaLote_ComPag DEFAULT (0);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CobrancaLote_Status' AND object_id = OBJECT_ID('dbo.CobrancaLote'))
                CREATE INDEX IX_CobrancaLote_Status ON dbo.CobrancaLote (Status, CodEmp);
            IF OBJECT_ID('dbo.CobrancaLoteItem', 'U') IS NULL
            CREATE TABLE dbo.CobrancaLoteItem
            (
                Codigo       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CobrancaLoteItem PRIMARY KEY,
                CodLote      INT            NOT NULL,
                Ordem        INT            NOT NULL,
                CodCliente   INT            NOT NULL,
                Cliente      NVARCHAR(200)  NOT NULL,
                Telefone     VARCHAR(20)    NOT NULL,
                Titulos      INT            NOT NULL CONSTRAINT DF_CobrancaLoteItem_Tit DEFAULT (0),
                Valor        DECIMAL(18,2)  NOT NULL CONSTRAINT DF_CobrancaLoteItem_Valor DEFAULT (0),
                Status       VARCHAR(20)    NOT NULL,          -- PENDENTE, PROCESSANDO, ENVIADO, PULADO, ERRO, CANCELADO
                Mensagem     NVARCHAR(500)  NULL,
                Tentativas   INT            NOT NULL CONSTRAINT DF_CobrancaLoteItem_Tent DEFAULT (0),
                ProcessadoEm DATETIME       NULL,
                CONSTRAINT UQ_CobrancaLoteItem UNIQUE (CodLote, CodCliente)
            );
            IF OBJECT_ID('dbo.CobrancaLoteExcluido', 'U') IS NULL
            CREATE TABLE dbo.CobrancaLoteExcluido
            (
                CodEmp     INT           NOT NULL,
                CodCliente INT           NOT NULL,
                Nome       NVARCHAR(200) NOT NULL,
                Usuario    NVARCHAR(100) NOT NULL,
                CriadoEm   DATETIME      NOT NULL CONSTRAINT DF_CobrancaLoteExcluido_Criado DEFAULT (GETDATE()),
                CONSTRAINT PK_CobrancaLoteExcluido PRIMARY KEY (CodEmp, CodCliente)
            );
            """);
        _tabelasCobrancaOk = true;
    }
}
