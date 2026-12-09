using Dapper;
using EvolutCRM.Models;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;

namespace EvolutCRM.Services;

/// <summary>
/// Desconto da indicação direto na mensalidade (Indique e Ganhe).
///
/// Regra:
///  - Indicação "Confirmado" → o cliente que indicou ganha R$ 10 em cada mensalidade EM ABERTO
///    (VendaC com Mensalidade = 'S' e o título dela em ContaReceber sem pagamento).
///  - Mensalidade com boleto ou PIX já emitido não muda (nem para dar, nem para tirar):
///    vale a partir da próxima.
///  - Saiu de "Confirmado" (Cancelado, Não virou cliente, Pendente) → tira o desconto que o HELP deu,
///    nas mensalidades em aberto (atual e próximas). As pagas ficam como estão.
///  - Como o desconto aparece na venda (valor cheio continua no PrecoVenda / SubTotal):
///      VendaD: DescontoTotal + 10, PrecoTotal − 10
///      VendaC: Desconto + 10, TotalVenda − 10, Observacao + "Desconto por indicação (#N)"
///      ContaReceber: Valor − 10 (o título acompanha a venda)
///  - Cada desconto dado fica em dbo.IndicacaoDescontoVenda: nunca desconta duas vezes a mesma
///    indicação na mesma venda e, ao retirar, devolve exatamente o que deu.
///  - Mensalidades geradas depois (à mão, com o valor cheio) recebem o desconto na conferência
///    de hora em hora (IndicacaoDescontoBackgroundService).
///  - Indicações confirmadas antes desta automação (desconto dado à mão) ficam marcadas como ANTIGA
///    e não são tocadas até o acerto na tela de Indicações (AcertarAntigasClienteAsync).
/// </summary>
public sealed class IndicacaoDescontoService
{
    public const decimal ValorDesconto = IndicacaoMensalidadeModel.DescontoPorIndicacao;
    public const string UsuarioAutomatico = "HELP (automático)";

    private static volatile bool _tabelaOk;
    private static readonly SemaphoreSlim _criandoTabela = new(1, 1);
    private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    private readonly string _conn;

    public IndicacaoDescontoService(IConfiguration configuration)
        => _conn = configuration.GetConnectionString("Connection")!;

    /// <summary>Texto que vai na observação da venda. Entre parênteses para "#1" não casar com "#10".</summary>
    public static string Marcador(int codIndicacao) => $"Desconto por indicação (#{codIndicacao})";

    // Mensalidades em aberto do cliente (1 título e 1 item por venda, como todas as mensalidades do sistema)
    private const string SqlVendasAbertas = """
        SELECT V.Codigo AS CodVendaC, CR.Codigo AS CodTitulo, V.DataVencimento,
               ISNULL(V.TotalVenda, 0) AS TotalVenda, ISNULL(V.SubTotal, 0) AS SubTotal, ISNULL(V.Desconto, 0) AS Desconto,
               ISNULL(CR.Valor, 0) AS ValorTitulo,
               CAST(CASE WHEN ISNULL(CR.BoletoInterCodigoSolicitacao, '') <> '' OR ISNULL(CR.NossoNumero, '') <> ''
                              OR ISNULL(CR.PixCopiaECola, '') <> '' THEN 1 ELSE 0 END AS bit) AS TemBoleto,
               D.Codigo AS CodItem, ISNULL(D.Quantidade, 1) AS Quantidade
        FROM VendaC V
        INNER JOIN ContaReceber CR ON CR.CodVendaC = V.Codigo AND CR.CodEmp = V.CodEmp
        INNER JOIN VendaD D ON D.CodigoVendaC = V.Codigo AND D.CodEmp = V.CodEmp
        WHERE V.CodEmp = @Empresa AND V.CodCliente = @Cliente AND V.Mensalidade = 'S'
          AND CR.DataPagamento IS NULL AND CR.ValorPago IS NULL
          AND (SELECT COUNT(*) FROM ContaReceber X WHERE X.CodVendaC = V.Codigo AND X.CodEmp = V.CodEmp) = 1
          AND (SELECT COUNT(*) FROM VendaD Y WHERE Y.CodigoVendaC = V.Codigo AND Y.CodEmp = V.CodEmp) = 1
        ORDER BY V.DataVencimento, V.Codigo;
        """;

    // Título ainda pode mudar: em aberto e sem boleto/PIX emitido
    private const string CondTituloLivre = """
        DataPagamento IS NULL AND ValorPago IS NULL
        AND ISNULL(BoletoInterCodigoSolicitacao, '') = '' AND ISNULL(NossoNumero, '') = '' AND ISNULL(PixCopiaECola, '') = ''
        """;

    private sealed class VendaAberta
    {
        public int CodVendaC { get; set; }
        public int CodTitulo { get; set; }
        public DateTime? DataVencimento { get; set; }
        public decimal TotalVenda { get; set; }
        public decimal SubTotal { get; set; }
        public decimal Desconto { get; set; }
        public decimal ValorTitulo { get; set; }
        public bool TemBoleto { get; set; }
        public int CodItem { get; set; }
        public decimal Quantidade { get; set; }
    }

    private sealed class DescontoAtivo
    {
        public int Codigo { get; set; }
        public int CodVendaC { get; set; }
        public int CodTitulo { get; set; }
        public decimal Valor { get; set; }
    }

    // ───────────────────────── sincronizar uma indicação ─────────────────────────

    /// <summary>
    /// Deixa as mensalidades em aberto de acordo com o status da indicação
    /// (dá o desconto se "Confirmado", tira se não). Pode ser chamado quantas vezes quiser.
    /// </summary>
    public async Task<IndicacaoDescontoResultado> SincronizarIndicacaoAsync(int codEmp, int codIndicacao, string usuario)
    {
        await GarantirTabelaAsync();
        var r = new IndicacaoDescontoResultado();
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await TravarEmpresaAsync(conn, tx, codEmp);

        var ind = await conn.QuerySingleOrDefaultAsync<(int CodCliente, string Status, bool Mensalista, bool Antiga, string Nome)>("""
            SELECT I.CodCliente, I.Status,
                   CAST(CASE WHEN UPPER(ISNULL(C.ClienteMensalista, 'N')) = 'S' THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.IndicacaoDescontoVenda A
                                          WHERE A.CodIndicacao = I.Codigo AND A.Situacao = 'ANTIGA') THEN 1 ELSE 0 END AS bit),
                   ISNULL(I.NomeFantasia, '')
            FROM ClienteIndicacao I
            LEFT JOIN Cliente C ON C.Codigo = I.CodCliente AND C.CodEmp = I.CodEmp
            WHERE I.Codigo = @Ind AND I.CodEmp = @Empresa;
            """, new { Ind = codIndicacao, Empresa = codEmp }, tx);
        if (ind.CodCliente == 0) { await tx.CommitAsync(); return r; }
        if (ind.Antiga)
        {
            r.Avisos.Add("Indicação anterior ao desconto automático: faça o acerto em \"Acertar indicações antigas\".");
            await tx.CommitAsync();
            return r;
        }

        if (ind.Status == IndicacaoStatus.Confirmada)
        {
            if (ind.Mensalista) await AplicarAsync(conn, tx, codEmp, codIndicacao, ind.CodCliente, usuario, "AUTO", r);
            else r.Avisos.Add("O cliente que indicou não é mensalista: não gera desconto.");
        }
        else
            await RetirarAsync(conn, tx, codEmp, codIndicacao, usuario, r);

        if (r.Mudou)
            await LogAsync(conn, tx, codEmp, usuario,
                $"Indicação {codIndicacao} ({ind.Nome}) · cliente {ind.CodCliente} · status {IndicacaoStatus.Rotulo(ind.Status)}: {r.Resumo()}");
        await tx.CommitAsync();
        return r;
    }

    /// <summary>Conferência periódica: confirmadas sem desconto em alguma mensalidade em aberto e não confirmadas com desconto ativo.</summary>
    public async Task<int> SincronizarTudoAsync(CancellationToken ct)
    {
        await GarantirTabelaAsync();
        List<(int CodEmp, int Codigo)> pendentes;
        await using (var conn = new SqlConnection(_conn))
            pendentes = (await conn.QueryAsync<(int CodEmp, int Codigo)>("""
                SELECT I.CodEmp, I.Codigo
                FROM ClienteIndicacao I
                WHERE (I.Status = 'Confirmada'
                       AND NOT EXISTS (SELECT 1 FROM dbo.IndicacaoDescontoVenda A WHERE A.CodIndicacao = I.Codigo AND A.Situacao = 'ANTIGA'))
                   OR (I.Status <> 'Confirmada'
                       AND EXISTS (SELECT 1 FROM dbo.IndicacaoDescontoVenda A WHERE A.CodIndicacao = I.Codigo AND A.Situacao = 'ATIVO'));
                """)).ToList();
        var mudou = 0;
        foreach (var (emp, cod) in pendentes)
        {
            ct.ThrowIfCancellationRequested();
            var r = await SincronizarIndicacaoAsync(emp, cod, UsuarioAutomatico);
            if (r.Mudou) mudou++;
        }
        return mudou;
    }

    // ───────────────────────── dar / tirar ─────────────────────────

    private static async Task AplicarAsync(SqlConnection conn, SqlTransaction tx, int codEmp, int codIndicacao, int codCliente,
        string usuario, string origem, IndicacaoDescontoResultado r)
    {
        var jaTem = (await conn.QueryAsync<int>("""
            SELECT CodVendaC FROM dbo.IndicacaoDescontoVenda
            WHERE CodIndicacao = @Ind AND Situacao = 'ATIVO';
            """, new { Ind = codIndicacao }, tx)).ToHashSet();
        var vendas = (await conn.QueryAsync<VendaAberta>(SqlVendasAbertas, new { Empresa = codEmp, Cliente = codCliente }, tx)).ToList();

        foreach (var v in vendas.Where(v => !jaTem.Contains(v.CodVendaC)))
        {
            if (v.TemBoleto) { r.PuladosBoleto++; continue; }   // boleto/PIX emitido: fica para a próxima
            if (await AplicarNaVendaAsync(conn, tx, codEmp, codIndicacao, codCliente, v, usuario, origem))
            {
                r.Aplicados++;
                r.Detalhes.Add($"{Venc(v.DataVencimento)}: {Moeda(v.TotalVenda)} → {Moeda(Math.Max(0, v.TotalVenda - ValorDesconto))}");
            }
        }
    }

    private static async Task<bool> AplicarNaVendaAsync(SqlConnection conn, SqlTransaction tx, int codEmp, int codIndicacao,
        int codCliente, VendaAberta v, string usuario, string origem)
    {
        var valor = Math.Min(ValorDesconto, v.TotalVenda);   // a mensalidade nunca fica negativa
        if (valor <= 0) return false;

        // O título primeiro: se nesse meio-tempo foi pago ou ganhou boleto, não mexe em nada
        var titulo = await conn.ExecuteAsync($"""
            UPDATE ContaReceber SET Valor = ISNULL(Valor, 0) - @Valor
            WHERE Codigo = @Titulo AND CodEmp = @Empresa AND {CondTituloLivre};
            """, new { Valor = valor, Titulo = v.CodTitulo, Empresa = codEmp }, tx);
        if (titulo != 1) return false;

        await conn.ExecuteAsync("""
            UPDATE VendaD SET DescontoTotal = ISNULL(DescontoTotal, 0) + @Valor, PrecoTotal = ISNULL(PrecoTotal, 0) - @Valor
            WHERE Codigo = @Item AND CodEmp = @Empresa;
            UPDATE VendaC SET Desconto = ISNULL(Desconto, 0) + @Valor, TotalVenda = ISNULL(TotalVenda, 0) - @Valor,
                   Observacao = LEFT(CASE WHEN LTRIM(RTRIM(ISNULL(Observacao, ''))) = '' THEN @Marca
                                          ELSE LTRIM(RTRIM(Observacao)) + '; ' + @Marca END, 200)
            WHERE Codigo = @Venda AND CodEmp = @Empresa;
            INSERT INTO dbo.IndicacaoDescontoVenda (CodEmp, CodIndicacao, CodCliente, CodVendaC, CodTitulo, Valor, Origem, Situacao, AplicadoPor)
            VALUES (@Empresa, @Ind, @Cliente, @Venda, @Titulo, @Valor, @Origem, 'ATIVO', @Usuario);
            """, new { Valor = valor, Item = v.CodItem, Venda = v.CodVendaC, Titulo = v.CodTitulo, Empresa = codEmp,
                Marca = Marcador(codIndicacao), Ind = codIndicacao, Cliente = codCliente, Origem = origem, Usuario = Corta(usuario, 100) }, tx);
        return true;
    }

    private static async Task RetirarAsync(SqlConnection conn, SqlTransaction tx, int codEmp, int codIndicacao,
        string usuario, IndicacaoDescontoResultado r)
    {
        var ativos = (await conn.QueryAsync<DescontoAtivo>("""
            SELECT Codigo, CodVendaC, CodTitulo, Valor FROM dbo.IndicacaoDescontoVenda
            WHERE CodIndicacao = @Ind AND CodEmp = @Empresa AND Situacao = 'ATIVO';
            """, new { Ind = codIndicacao, Empresa = codEmp }, tx)).ToList();

        foreach (var a in ativos)
        {
            var titulo = await conn.ExecuteAsync($"""
                UPDATE ContaReceber SET Valor = ISNULL(Valor, 0) + @Valor
                WHERE Codigo = @Titulo AND CodEmp = @Empresa AND {CondTituloLivre};
                """, new { a.Valor, Titulo = a.CodTitulo, Empresa = codEmp }, tx);

            string situacao;
            if (titulo == 1)
            {
                var marca = Marcador(codIndicacao);
                await conn.ExecuteAsync("""
                    UPDATE VendaD SET DescontoTotal = ISNULL(DescontoTotal, 0) - @Valor, PrecoTotal = ISNULL(PrecoTotal, 0) + @Valor
                    WHERE CodigoVendaC = @Venda AND CodEmp = @Empresa;
                    UPDATE VendaC SET Desconto = ISNULL(Desconto, 0) - @Valor, TotalVenda = ISNULL(TotalVenda, 0) + @Valor,
                           Observacao = NULLIF(LTRIM(RTRIM(
                               REPLACE(REPLACE(REPLACE(ISNULL(Observacao, ''), '; ' + @Marca, ''), @Marca + '; ', ''), @Marca, ''))), '')
                    WHERE Codigo = @Venda AND CodEmp = @Empresa;
                    """, new { a.Valor, Venda = a.CodVendaC, Empresa = codEmp, Marca = marca }, tx);
                situacao = "RETIRADO";
                r.Retirados++;
            }
            else
            {
                // Não dá para mexer: pago (fica como está), boleto/PIX emitido (vale a partir da próxima) ou título apagado
                var estado = await conn.QuerySingleOrDefaultAsync<(int Existe, int Pago)>("""
                    SELECT 1, CASE WHEN DataPagamento IS NOT NULL OR ValorPago IS NOT NULL THEN 1 ELSE 0 END
                    FROM ContaReceber WHERE Codigo = @Titulo AND CodEmp = @Empresa;
                    """, new { Titulo = a.CodTitulo, Empresa = codEmp }, tx);
                situacao = estado.Existe == 0 ? "RETIRADO" : estado.Pago == 1 ? "MANTIDO_PAGO" : "MANTIDO_BOLETO";
                if (situacao == "MANTIDO_PAGO") r.MantidosPagos++;
                else if (situacao == "MANTIDO_BOLETO") r.MantidosBoleto++;
            }

            await conn.ExecuteAsync("""
                UPDATE dbo.IndicacaoDescontoVenda SET Situacao = @Situacao, EncerradoEm = GETDATE(), EncerradoPor = @Usuario
                WHERE Codigo = @Codigo;
                """, new { Situacao = situacao, Usuario = Corta(usuario, 100), a.Codigo }, tx);
        }
    }

    // ───────────────────────── indicações antigas (desconto dado à mão) ─────────────────────────

    public async Task<bool> EhAntigaPendenteAsync(int codIndicacao)
    {
        await GarantirTabelaAsync();
        await using var conn = new SqlConnection(_conn);
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.IndicacaoDescontoVenda WHERE CodIndicacao = @Ind AND Situacao = 'ANTIGA';",
            new { Ind = codIndicacao }) > 0;
    }

    /// <summary>Clientes com indicações confirmadas antes da automação, esperando o acerto.</summary>
    public async Task<List<IndicacaoAntigaModel>> ListarAntigasAsync(int codEmp)
    {
        await GarantirTabelaAsync();
        await using var conn = new SqlConnection(_conn);
        var clientes = (await conn.QueryAsync<IndicacaoAntigaModel>("""
            SELECT A.CodCliente,
                   MAX(ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), ISNULL(C.Nome, ''))) AS Nome,
                   COUNT(*) AS Quantidade,
                   MAX(C.ValorMensalidade) AS ValorMensalidade
            FROM dbo.IndicacaoDescontoVenda A
            INNER JOIN ClienteIndicacao I ON I.Codigo = A.CodIndicacao AND I.CodEmp = A.CodEmp AND I.Status = 'Confirmada'
            LEFT JOIN Cliente C ON C.Codigo = A.CodCliente AND C.CodEmp = A.CodEmp
            WHERE A.CodEmp = @Empresa AND A.Situacao = 'ANTIGA'
            GROUP BY A.CodCliente
            ORDER BY MAX(ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), ISNULL(C.Nome, '')));
            """, new { Empresa = codEmp })).ToList();
        foreach (var c in clientes)
        {
            c.Vendas = (await conn.QueryAsync<VendaAberta>(SqlVendasAbertas, new { Empresa = codEmp, Cliente = c.CodCliente }))
                .Select(v => new IndicacaoVendaAbertaModel
                {
                    CodVendaC = v.CodVendaC, CodTitulo = v.CodTitulo, Vencimento = v.DataVencimento,
                    Valor = v.TotalVenda, TemBoleto = v.TemBoleto, Quantidade = v.Quantidade, JaSeparado = v.Desconto != 0
                }).ToList();
            c.PrecoCheioSugerido = (c.ValorMensalidade ?? 0) + c.Quantidade * ValorDesconto;
        }
        return clientes;
    }

    /// <summary>
    /// Acerto único de um cliente com indicações antigas: grava o preço cheio no cadastro e, em cada
    /// mensalidade em aberto, separa o desconto que já foi dado à mão (o total não muda) ou aplica
    /// (se ela está com o preço cheio). Valor que não bate com nenhum dos dois fica como está, com aviso.
    /// </summary>
    public async Task<IndicacaoDescontoResultado> AcertarAntigasClienteAsync(int codEmp, int codCliente, decimal precoCheio, string usuario)
    {
        await GarantirTabelaAsync();
        precoCheio = Math.Round(precoCheio, 2);
        if (precoCheio <= 0) throw new InvalidOperationException("Informe o valor cheio da mensalidade.");

        var r = new IndicacaoDescontoResultado();
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await TravarEmpresaAsync(conn, tx, codEmp);

        var indicacoes = (await conn.QueryAsync<int>("""
            SELECT A.CodIndicacao FROM dbo.IndicacaoDescontoVenda A
            INNER JOIN ClienteIndicacao I ON I.Codigo = A.CodIndicacao AND I.CodEmp = A.CodEmp AND I.Status = 'Confirmada'
            WHERE A.CodEmp = @Empresa AND A.CodCliente = @Cliente AND A.Situacao = 'ANTIGA';
            """, new { Empresa = codEmp, Cliente = codCliente }, tx)).Distinct().OrderBy(x => x).ToList();
        if (indicacoes.Count == 0) throw new InvalidOperationException("Este cliente não tem indicação antiga para acertar. Atualize a tela.");

        var descontoTotal = indicacoes.Count * ValorDesconto;
        if (precoCheio < descontoTotal)
            throw new InvalidOperationException($"O valor cheio ({Moeda(precoCheio)}) é menor que o desconto das indicações ({Moeda(descontoTotal)}).");
        var comDesconto = precoCheio - descontoTotal;

        var anterior = await conn.ExecuteScalarAsync<decimal?>(
            "SELECT ValorMensalidade FROM Cliente WHERE Codigo = @Cliente AND CodEmp = @Empresa;",
            new { Cliente = codCliente, Empresa = codEmp }, tx);
        await conn.ExecuteAsync("UPDATE Cliente SET ValorMensalidade = @Cheio WHERE Codigo = @Cliente AND CodEmp = @Empresa;",
            new { Cheio = precoCheio, Cliente = codCliente, Empresa = codEmp }, tx);
        r.Detalhes.Add($"Mensalidade no cadastro: {Moeda(anterior ?? 0)} → {Moeda(precoCheio)} (valor cheio)");

        var marcas = string.Join("; ", indicacoes.Select(Marcador));
        foreach (var v in (await conn.QueryAsync<VendaAberta>(SqlVendasAbertas, new { Empresa = codEmp, Cliente = codCliente }, tx)).ToList())
        {
            var total = Math.Round(v.TotalVenda, 2);
            if (v.Desconto != 0)
            {
                r.Avisos.Add($"{Venc(v.DataVencimento)}: a venda já tem desconto lançado ({Moeda(v.Desconto)}). Não mexi.");
            }
            else if (v.Quantidade != 1)
            {
                r.Avisos.Add($"{Venc(v.DataVencimento)}: o item da venda tem quantidade {v.Quantidade:0.##}. Não mexi.");
            }
            else if (total == comDesconto)
            {
                // Já está com o desconto dado à mão: só separa (preço cheio + desconto). O total e o título não mudam.
                await conn.ExecuteAsync("""
                    UPDATE VendaD SET PrecoVenda = @Cheio, DescontoTotal = @Desconto, PrecoTotal = @Total
                    WHERE Codigo = @Item AND CodEmp = @Empresa;
                    UPDATE VendaC SET SubTotal = @Cheio, Desconto = @Desconto, TotalVenda = @Total,
                           Observacao = LEFT(CASE WHEN LTRIM(RTRIM(ISNULL(Observacao, ''))) = '' THEN @Marcas
                                                  ELSE LTRIM(RTRIM(Observacao)) + '; ' + @Marcas END, 200)
                    WHERE Codigo = @Venda AND CodEmp = @Empresa;
                    """, new { Cheio = precoCheio, Desconto = descontoTotal, Total = comDesconto, Item = v.CodItem,
                        Venda = v.CodVendaC, Empresa = codEmp, Marcas = marcas }, tx);
                foreach (var ind in indicacoes)
                    await conn.ExecuteAsync("""
                        INSERT INTO dbo.IndicacaoDescontoVenda (CodEmp, CodIndicacao, CodCliente, CodVendaC, CodTitulo, Valor, Origem, Situacao, AplicadoPor)
                        VALUES (@Empresa, @Ind, @Cliente, @Venda, @Titulo, @Valor, 'ANTIGA', 'ATIVO', @Usuario);
                        """, new { Empresa = codEmp, Ind = ind, Cliente = codCliente, Venda = v.CodVendaC, Titulo = v.CodTitulo,
                            Valor = ValorDesconto, Usuario = Corta(usuario, 100) }, tx);
                r.Separados++;
                r.Detalhes.Add($"{Venc(v.DataVencimento)}: já estava com o desconto ({Moeda(total)}): separado em {Moeda(precoCheio)} − {Moeda(descontoTotal)}");
            }
            else if (total == precoCheio)
            {
                if (v.TemBoleto)
                {
                    r.PuladosBoleto++;
                    r.Detalhes.Add($"{Venc(v.DataVencimento)}: com boleto/PIX emitido no valor cheio: fica assim, o desconto vale a partir da próxima");
                    continue;
                }
                foreach (var ind in indicacoes)
                {
                    v.TotalVenda = await conn.ExecuteScalarAsync<decimal>(
                        "SELECT ISNULL(TotalVenda, 0) FROM VendaC WHERE Codigo = @Venda AND CodEmp = @Empresa;",
                        new { Venda = v.CodVendaC, Empresa = codEmp }, tx);
                    if (await AplicarNaVendaAsync(conn, tx, codEmp, ind, codCliente, v, usuario, "ANTIGA")) r.Aplicados++;
                }
                r.Detalhes.Add($"{Venc(v.DataVencimento)}: estava com o valor cheio ({Moeda(total)}): recebeu o desconto");
            }
            else
            {
                r.Avisos.Add($"{Venc(v.DataVencimento)}: está com {Moeda(total)}, que não é o valor cheio ({Moeda(precoCheio)}) "
                    + $"nem o valor com desconto ({Moeda(comDesconto)}). Não mexi: confira à mão.");
            }
        }

        // A partir daqui o cliente segue a regra automática
        await conn.ExecuteAsync("""
            DELETE FROM dbo.IndicacaoDescontoVenda
            WHERE CodEmp = @Empresa AND CodCliente = @Cliente AND Situacao = 'ANTIGA' AND CodIndicacao IN @Indicacoes;
            """, new { Empresa = codEmp, Cliente = codCliente, Indicacoes = indicacoes }, tx);

        await LogAsync(conn, tx, codEmp, usuario,
            $"Acerto de indicações antigas · cliente {codCliente} · indicações {string.Join(", ", indicacoes)} · valor cheio {Moeda(precoCheio)}: "
            + string.Join(" | ", r.Detalhes.Concat(r.Avisos)));
        await tx.CommitAsync();
        return r;
    }

    // ───────────────────────── auxiliares ─────────────────────────

    private static async Task TravarEmpresaAsync(SqlConnection conn, SqlTransaction tx, int codEmp)
    {
        // Tela e conferência automática não mexem ao mesmo tempo nas mensalidades da empresa
        var status = await conn.QuerySingleAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource = @Recurso, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 20000;
            SELECT @r;
            """, new { Recurso = $"HELP:INDICACAO_DESCONTO:{codEmp}" }, tx);
        if (status < 0) throw new InvalidOperationException("O desconto das indicações está sendo ajustado agora. Tente de novo em instantes.");
    }

    private static async Task LogAsync(SqlConnection conn, SqlTransaction tx, int codEmp, string usuario, string detalhe)
    {
        await conn.ExecuteAsync("""
            INSERT INTO ParametrosHelp (CodEmp, Tipo, Sistema, Versao, Titulo, Detalhe, DataHora, Ativo, Destaque, Usuario)
            VALUES (@Empresa, 'LOG_FINANCEIRO', 'HELP', @EmpresaTexto, 'INDICACAO_DESCONTO', @Detalhe, GETDATE(), 'S', 'N', @Usuario);
            """, new { Empresa = codEmp, EmpresaTexto = codEmp.ToString(), Detalhe = Corta(detalhe, 3900),
                Usuario = Corta((usuario ?? "").Trim().ToUpperInvariant(), 100) }, tx);
    }

    private async Task GarantirTabelaAsync()
    {
        if (_tabelaOk) return;
        await _criandoTabela.WaitAsync();
        try
        {
            if (_tabelaOk) return;
            await using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            var existe = await conn.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('dbo.IndicacaoDescontoVenda', 'U') IS NULL THEN 0 ELSE 1 END;");
            if (existe == 0)
            {
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
                await conn.ExecuteAsync("""
                    CREATE TABLE dbo.IndicacaoDescontoVenda
                    (
                        Codigo       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IndicacaoDescontoVenda PRIMARY KEY,
                        CodEmp       INT            NOT NULL,
                        CodIndicacao INT            NOT NULL,          -- ClienteIndicacao.Codigo
                        CodCliente   INT            NOT NULL,          -- quem indicou (quem ganha o desconto)
                        CodVendaC    INT            NOT NULL,          -- 0 nas marcações ANTIGA
                        CodTitulo    INT            NOT NULL,          -- ContaReceber.Codigo
                        Valor        DECIMAL(18,2)  NOT NULL,
                        Origem       VARCHAR(10)    NOT NULL,          -- AUTO ou ANTIGA
                        Situacao     VARCHAR(20)    NOT NULL,          -- ATIVO, RETIRADO, MANTIDO_PAGO, MANTIDO_BOLETO, ANTIGA
                        AplicadoEm   DATETIME       NOT NULL CONSTRAINT DF_IndicacaoDescontoVenda_Aplicado DEFAULT (GETDATE()),
                        AplicadoPor  NVARCHAR(100)  NOT NULL,
                        EncerradoEm  DATETIME       NULL,
                        EncerradoPor NVARCHAR(100)  NULL
                    );
                    CREATE INDEX IX_IndicacaoDescontoVenda_Indicacao ON dbo.IndicacaoDescontoVenda (CodIndicacao, Situacao) INCLUDE (CodVendaC);
                    CREATE INDEX IX_IndicacaoDescontoVenda_Cliente ON dbo.IndicacaoDescontoVenda (CodEmp, CodCliente, Situacao);
                    """, transaction: tx);
                // Indicações já confirmadas tiveram o desconto dado à mão: ficam esperando o acerto (não são tocadas sozinhas)
                await conn.ExecuteAsync("""
                    INSERT INTO dbo.IndicacaoDescontoVenda (CodEmp, CodIndicacao, CodCliente, CodVendaC, CodTitulo, Valor, Origem, Situacao, AplicadoPor)
                    SELECT CodEmp, Codigo, CodCliente, 0, 0, 0, 'ANTIGA', 'ANTIGA', 'HELP (implantação)'
                    FROM ClienteIndicacao WHERE Status = 'Confirmada';
                    """, transaction: tx);
                await tx.CommitAsync();
            }
            // "Em contato" deixou de existir: passa a ser Pendente
            await conn.ExecuteAsync("UPDATE ClienteIndicacao SET Status = 'Recebida' WHERE Status = 'EmContato';");
            _tabelaOk = true;
        }
        finally { _criandoTabela.Release(); }
    }

    private static string Moeda(decimal v) => v.ToString("C", Br);
    private static string Venc(DateTime? d) => d is { } x ? $"venc. {x:dd/MM/yyyy}" : "sem vencimento";
    private static string Corta(string? s, int max) => (s ?? "").Length > max ? s![..max] : (s ?? "");
}

/// <summary>O que o ajuste do desconto fez (mostrado na tela e gravado no log financeiro).</summary>
public sealed class IndicacaoDescontoResultado
{
    public int Aplicados { get; set; }
    public int Retirados { get; set; }
    /// <summary>Mensalidades com boleto/PIX emitido que ficaram como estavam (vale a partir da próxima).</summary>
    public int PuladosBoleto { get; set; }
    public int MantidosBoleto { get; set; }
    public int MantidosPagos { get; set; }
    /// <summary>Acerto das antigas: mensalidades que já tinham o desconto à mão e só foram separadas.</summary>
    public int Separados { get; set; }
    public List<string> Detalhes { get; } = new();
    public List<string> Avisos { get; } = new();

    public bool Mudou => Aplicados + Retirados + MantidosBoleto + MantidosPagos + Separados > 0;

    public string Resumo()
    {
        var p = new List<string>();
        if (Aplicados > 0) p.Add($"desconto aplicado em {Aplicados} mensalidade(s) em aberto");
        if (Retirados > 0) p.Add($"desconto retirado de {Retirados} mensalidade(s) em aberto");
        if (Separados > 0) p.Add($"{Separados} mensalidade(s) que já tinham o desconto foram separadas (preço cheio + desconto)");
        if (PuladosBoleto > 0) p.Add($"{PuladosBoleto} com boleto/PIX emitido ficou(aram) como estava(m): vale a partir da próxima");
        if (MantidosBoleto > 0) p.Add($"{MantidosBoleto} com boleto/PIX emitido manteve o desconto: a cobrança volta a partir da próxima");
        if (MantidosPagos > 0) p.Add($"{MantidosPagos} já paga(s) ficou(aram) como estava(m)");
        return p.Count == 0 ? "nenhuma mensalidade em aberto para ajustar" : string.Join("; ", p);
    }
}
