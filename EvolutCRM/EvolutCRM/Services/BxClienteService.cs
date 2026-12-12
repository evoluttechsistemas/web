using System.Data;
using System.Data.SqlClient;

namespace EvolutCRM.Services
{
    public class BxClienteService
    {
        private readonly IConfiguration _config;
        private readonly UserState? _userState;

        public BxClienteService(IConfiguration config)
        {
            _config = config;
        }

        public BxClienteService(IConfiguration config, UserState userState)
        {
            _config = config;
            _userState = userState;
        }

        private string ConnectionString =>
            _config.GetConnectionString("Connection")
            ?? _config["Connection"]
            ?? throw new Exception("String de conexão 'Connection' não encontrada.");

        private int CodEmpAtual
        {
            get
            {
                if (_userState is not null && _userState.CurrentCompanyId > 0)
                    return _userState.CurrentCompanyId;

                return 2;
            }
        }

        private void AddCodEmp(SqlCommand cmd)
        {
            if (!cmd.Parameters.Contains("@CodEmp"))
                cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);
        }

        public async Task<List<BaixaReceberClienteDto>> BuscarClientesParaBaixaAsync(string filtro)
        {
            var lista = new List<BaixaReceberClienteDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var sql = @"
SELECT TOP 30
    C.Codigo,
    ISNULL(C.Nome, '') AS NomeCliente,
    ISNULL(C.Apelido, '') AS Apelido
FROM Cliente C
WHERE C.CodEmp = @CodEmp
    AND C.Codigo IN (
        SELECT DISTINCT CodCliente
        FROM ContaReceber
        WHERE CodEmp = @CodEmp
          AND CodCliente IS NOT NULL
    )
    AND (
        CAST(C.Codigo AS VARCHAR) LIKE '%' + @Filtro + '%'
        OR C.Nome LIKE '%' + @Filtro + '%'
        OR C.Apelido LIKE '%' + @Filtro + '%'
    )
ORDER BY ISNULL(NULLIF(C.Apelido,''), C.Nome);";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Filtro", filtro?.Trim() ?? "");

            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                lista.Add(new BaixaReceberClienteDto
                {
                    Codigo = Convert.ToInt32(reader["Codigo"]),
                    NomeCliente = reader["NomeCliente"]?.ToString() ?? "",
                    Apelido = reader["Apelido"]?.ToString() ?? ""
                });
            }

            return lista;
        }

        public async Task<List<ContaReceberDto>> ListarContasReceberClienteAsync(
            int codCliente,
            string situacao)
        {
            var lista = new List<ContaReceberDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var filtroSituacao = situacao switch
            {
                "abertos" => "AND CR.DataPagamento IS NULL",
                "pagos" => "AND CR.DataPagamento IS NOT NULL",
                _ => ""
            };

            var sql = $@"
SELECT
    CR.Codigo,
    ISNULL(CR.NomeTipoConta, '') AS NomeTipoConta,
    CR.DataMovimento,
    CR.DataVencimento,
    CR.NomeCliente,
    CR.Valor,
    ISNULL(CR.Parcela, '') AS Parcela,
    ISNULL(CR.TotalParcela, '') AS TotalParcela,
    ISNULL(CR.Observacao, '') AS Observacao,
    CR.DataPagamento,
    CR.ValorPago,
    ISNULL(CR.TipoPagamento, '') AS TipoPagamento,
    CR.CodCliente
FROM ContaReceber CR
WHERE CR.CodEmp = @CodEmp
  AND CR.CodCliente = @CodCliente
{filtroSituacao}
ORDER BY CR.DataVencimento ASC;";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);

            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                lista.Add(new ContaReceberDto
                {
                    Codigo = Convert.ToInt32(reader["Codigo"]),
                    NomeTipoConta = reader["NomeTipoConta"]?.ToString() ?? "",
                    DataMovimento = reader["DataMovimento"] == DBNull.Value
                        ? null
                        : Convert.ToDateTime(reader["DataMovimento"]),
                    DataVencimento = reader["DataVencimento"] == DBNull.Value
                        ? null
                        : Convert.ToDateTime(reader["DataVencimento"]),
                    NomeCliente = reader["NomeCliente"]?.ToString(),
                    Valor = reader["Valor"] == DBNull.Value
                        ? null
                        : Convert.ToDecimal(reader["Valor"]),
                    Parcela = reader["Parcela"]?.ToString(),
                    TotalParcela = reader["TotalParcela"]?.ToString(),
                    Observacao = reader["Observacao"]?.ToString(),
                    DataPagamento = reader["DataPagamento"] == DBNull.Value
                        ? null
                        : Convert.ToDateTime(reader["DataPagamento"]),
                    ValorPago = reader["ValorPago"] == DBNull.Value
                        ? null
                        : Convert.ToDecimal(reader["ValorPago"]),
                    TipoPagamento = reader["TipoPagamento"]?.ToString(),
                    CodCliente = Convert.ToInt32(reader["CodCliente"])
                });
            }

            return lista;
        }

        public async Task<List<ContaBancariaDto>> ListarContasBancariasAsync()
        {
            var lista = new List<ContaBancariaDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var sql = @"
SELECT
    Codigo,
    ISNULL(Descricao, '') AS Descricao,
    ISNULL(Agencia, '') AS Agencia,
    ISNULL(Conta, '') AS Conta,
    ISNULL(Banco, '') AS Banco
FROM ContaBancaria
WHERE CodEmp = @CodEmp
  AND ISNULL(Inativo, 'N') <> 'S'
ORDER BY Descricao;";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                lista.Add(new ContaBancariaDto
                {
                    Codigo = Convert.ToInt32(reader["Codigo"]),
                    Descricao = reader["Descricao"]?.ToString() ?? "",
                    Agencia = reader["Agencia"]?.ToString() ?? "",
                    Conta = reader["Conta"]?.ToString() ?? "",
                    Banco = reader["Banco"]?.ToString() ?? ""
                });
            }

            return lista;
        }

        public async Task<string> ExecutarBaixaReceberAsync(
            BaixaReceberInputDto input,
            string usuarioLogado)
        {
            if (!input.CodigosContaReceber.Any())
                return "Nenhum título selecionado.";

            var codigos = string.Join(",", input.CodigosContaReceber);

            var tipoPag = input.FormaPagamento switch
            {
                "Dinheiro" => "CRD",
                "Cheque à Vista" => "CRD",
                "Cheque a Prazo" => "CRD",
                "Cartão" => "CRD",
                "PIX" => "CRD",
                "Ticket" => "CRD",
                _ => "CRD"
            };

            var cheque = input.NumeroCheque ?? "";

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            using var tran = conn.BeginTransaction();

            try
            {
                var sqlBaixa = $@"
UPDATE ContaReceber
SET
    DataPagamento          = @DataPagamento,
    ValorPago              = @ValorPago,
    TipoPagamento          = @TipoPagamento,
    UsuarioUltimaGravacao  = @Usuario,
    DataHoraUltimaGravacao = GETDATE()
WHERE CodEmp = @CodEmp
  AND Codigo IN ({codigos});";

                using (var cmd = new SqlCommand(sqlBaixa, conn, tran))
                {
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@DataPagamento", input.DataPagamento);
                    cmd.Parameters.AddWithValue("@ValorPago", input.ValorTotal + input.Acrescimo);
                    cmd.Parameters.AddWithValue("@TipoPagamento", tipoPag);
                    cmd.Parameters.AddWithValue("@Usuario", usuarioLogado);

                    await cmd.ExecuteNonQueryAsync();
                }

                if (input.CodContaBancaria.HasValue)
                {
                    string descricaoOp = "ENTRADA RECEBIMENTO";

                    var sqlMov = @"
INSERT INTO MovimentacaoBancaria
(
    CodEmp,
    CodConta,
    Historico,
    CodContaPagar,
    CodigoOperacao,
    DescricaoOperacao,
    TipoCreditoDebito,
    DataMovimento,
    DataVencimento,
    Compensado,
    Estornado,
    DataCompensacao,
    SaldoAntComp,
    ValorMovimento,
    CodFornecedor,
    CodPlanoContas,
    ProvenienteDeBaixa,
    Cheque,
    CodTipoConta,
    TitulosBaixa,
    HistoricoID
)
VALUES
(
    @CodEmp,
    @CodConta,
    @Historico,
    -1,
    1,
    @DescricaoOp,
    'C',
    @DataMov,
    @DataVenc,
    'N',
    'N',
    @DataComp,
    0,
    @Valor,
    0,
    '',
    'S',
    @Cheque,
    1,
    @Titulos,
    ''
);";

                    using var cmd2 = new SqlCommand(sqlMov, conn, tran);
                    AddCodEmp(cmd2);

                    cmd2.Parameters.AddWithValue(
                        "@CodConta",
                        input.CodContaBancaria.Value);

                    var historico = (input.NomeCliente ?? "").Length > 100
                        ? input.NomeCliente!.Substring(0, 100)
                        : input.NomeCliente ?? "";

                    cmd2.Parameters.AddWithValue("@Historico", historico);
                    cmd2.Parameters.AddWithValue("@DescricaoOp", descricaoOp);
                    cmd2.Parameters.AddWithValue("@DataMov", input.DataPagamento);
                    cmd2.Parameters.AddWithValue("@DataVenc", input.DataPagamento);
                    cmd2.Parameters.AddWithValue("@DataComp", input.DataCompensacao);
                    cmd2.Parameters.AddWithValue("@Valor", input.ValorTotal + input.Acrescimo);
                    cmd2.Parameters.AddWithValue("@Cheque", cheque);
                    cmd2.Parameters.AddWithValue("@Titulos", codigos);

                    await cmd2.ExecuteNonQueryAsync();

                    var sqlCodConta = $@"
UPDATE ContaReceber
SET CodConta = @CodConta
WHERE CodEmp = @CodEmp
  AND Codigo IN ({codigos});";

                    using var cmd3 = new SqlCommand(sqlCodConta, conn, tran);
                    AddCodEmp(cmd3);
                    cmd3.Parameters.AddWithValue(
                        "@CodConta",
                        input.CodContaBancaria.Value);

                    await cmd3.ExecuteNonQueryAsync();
                }

                await tran.CommitAsync();
                return "ok";
            }
            catch (Exception ex)
            {
                await tran.RollbackAsync();
                return ex.Message;
            }
        }

        // ───────────── Lançamento rápido de parcelas (igual ao ERP) ─────────────

        /// <summary>Tipos de conta já usados no contas a receber da empresa (VENDA sempre aparece).</summary>
        public async Task<List<TipoContaReceberDto>> ListarTiposContaReceberAsync()
        {
            var lista = new List<TipoContaReceberDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
SELECT CodTipoConta, MAX(LTRIM(RTRIM(NomeTipoConta))) AS NomeTipoConta
FROM ContaReceber
WHERE CodEmp = @CodEmp
  AND CodTipoConta IS NOT NULL
  AND ISNULL(LTRIM(RTRIM(NomeTipoConta)), '') <> ''
GROUP BY CodTipoConta
ORDER BY CodTipoConta;", conn);
            AddCodEmp(cmd);

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lista.Add(new TipoContaReceberDto
                {
                    Codigo = Convert.ToInt32(reader["CodTipoConta"]),
                    Nome = reader["NomeTipoConta"]?.ToString() ?? ""
                });
            }

            if (!lista.Any(t => t.Codigo == 1))
                lista.Insert(0, new TipoContaReceberDto { Codigo = 1, Nome = "VENDA" });

            return lista;
        }

        /// <summary>
        /// Grava as parcelas no ContaReceber do mesmo jeito que o Lançamento Rápido Receber do ERP
        /// (TipoPagamento CRD, Parcela/TotalParcela, sem pagamento). Tudo numa transação: ou grava todas ou nenhuma.
        /// </summary>
        public async Task<(bool Ok, string Mensagem, List<int> Codigos)> LancarParcelasAsync(
            int codCliente,
            string nomeCliente,
            int codTipoConta,
            string nomeTipoConta,
            DateTime dataMovimento,
            IReadOnlyList<ParcelaLancamentoDto> parcelas,
            string? observacao,
            string usuario)
        {
            var codigos = new List<int>();

            if (codCliente <= 0) return (false, "Selecione o cliente.", codigos);
            if (parcelas == null || parcelas.Count == 0) return (false, "Gere as parcelas antes de salvar.", codigos);
            if (parcelas.Count > 120) return (false, "No máximo 120 parcelas por lançamento.", codigos);
            if (parcelas.Any(p => p.Valor <= 0)) return (false, "Todas as parcelas precisam ter valor maior que zero.", codigos);
            if (string.IsNullOrWhiteSpace(nomeTipoConta)) return (false, "Selecione o tipo de conta.", codigos);

            var obs = (observacao ?? "").Trim();
            if (obs.Length > 250) obs = obs[..250];
            var usu = (usuario ?? "").Trim().ToUpperInvariant();
            if (usu.Length > 50) usu = usu[..50];

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            using var tran = conn.BeginTransaction();

            try
            {
                // O Codigo é identity? (se não for, calcula o próximo com trava, para dois lançamentos não pegarem o mesmo)
                bool identity;
                using (var cmdId = new SqlCommand(
                    "SELECT ISNULL(COLUMNPROPERTY(OBJECT_ID('dbo.ContaReceber'), 'Codigo', 'IsIdentity'), 0);", conn, tran))
                    identity = Convert.ToInt32(await cmdId.ExecuteScalarAsync()) == 1;

                // Nome do cliente como está no cadastro (o ERP grava o Nome)
                string nome = nomeCliente ?? "";
                using (var cmdNome = new SqlCommand(
                    "SELECT TOP 1 Nome FROM Cliente WHERE Codigo = @CodCliente AND CodEmp = @CodEmp;", conn, tran))
                {
                    AddCodEmp(cmdNome);
                    cmdNome.Parameters.AddWithValue("@CodCliente", codCliente);
                    var r = await cmdNome.ExecuteScalarAsync();
                    if (r != null && r != DBNull.Value && !string.IsNullOrWhiteSpace(r.ToString()))
                        nome = r.ToString()!.Trim();
                }

                const string colunas = @"
    CodTipoConta, NomeTipoConta, DataMovimento, DataVencimento, CodCliente, NomeCliente,
    Valor, Parcela, TotalParcela, Observacao, TipoPagamento, CodEmp,
    DataHoraUltimaGravacao, UsuarioUltimaGravacao";
                const string valores = @"
    @CodTipoConta, @NomeTipoConta, @DataMovimento, @DataVencimento, @CodCliente, @NomeCliente,
    @Valor, @Parcela, @TotalParcela, @Observacao, 'CRD', @CodEmp,
    GETDATE(), @Usuario";

                var sql = identity
                    ? $"INSERT INTO ContaReceber ({colunas}) VALUES ({valores}); SELECT CAST(SCOPE_IDENTITY() AS int);"
                    : $@"DECLARE @Novo int = (SELECT ISNULL(MAX(Codigo), 0) + 1 FROM ContaReceber WITH (UPDLOCK, HOLDLOCK));
INSERT INTO ContaReceber (Codigo, {colunas}) VALUES (@Novo, {valores});
SELECT @Novo;";

                var total = parcelas.Count;
                foreach (var p in parcelas.OrderBy(p => p.Numero))
                {
                    using var cmd = new SqlCommand(sql, conn, tran);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@CodTipoConta", codTipoConta);
                    cmd.Parameters.AddWithValue("@NomeTipoConta", nomeTipoConta.Trim());
                    cmd.Parameters.AddWithValue("@DataMovimento", dataMovimento.Date);
                    cmd.Parameters.AddWithValue("@DataVencimento", p.Vencimento.Date);
                    cmd.Parameters.AddWithValue("@CodCliente", codCliente);
                    cmd.Parameters.AddWithValue("@NomeCliente", nome);
                    cmd.Parameters.AddWithValue("@Valor", Math.Round(p.Valor, 2));
                    cmd.Parameters.AddWithValue("@Parcela", p.Numero);
                    cmd.Parameters.AddWithValue("@TotalParcela", total);
                    cmd.Parameters.AddWithValue("@Observacao", obs);
                    cmd.Parameters.AddWithValue("@Usuario", usu);

                    codigos.Add(Convert.ToInt32(await cmd.ExecuteScalarAsync()));
                }

                tran.Commit();
                return (true, $"{codigos.Count} parcela(s) lançada(s).", codigos);
            }
            catch (Exception ex)
            {
                try { tran.Rollback(); } catch { }
                codigos.Clear();
                return (false, "Erro ao lançar: " + ex.Message, codigos);
            }
        }

        /// <summary>
        /// Cancela (exclui) títulos em aberto, do mesmo jeito que o cancelamento do ERP:
        /// - título que veio de VENDA: exclui VendaD → lançamento VENDA do CaixaD → VendaC → ContaReceber,
        ///   registrando antes em VendaCancelamentoC/D e ContaReceberCancelamento (quem cancelou e quando);
        /// - título avulso: registra em ContaReceberCancelamento e exclui.
        /// Não exclui nada se algum título estiver pago, tiver boleto/PIX gerado, vier de OS/faturamento/
        /// devolução/troca do ERP, se a venda tiver nota fiscal/SAT, ou se a venda tiver outro título que
        /// não foi selecionado — devolve quais são e o motivo.
        /// </summary>
        public async Task<(bool Ok, string Mensagem)> CancelarTitulosAsync(IReadOnlyList<int> codigos)
        {
            if (codigos == null || codigos.Count == 0) return (false, "Selecione os títulos.");

            var lista = codigos.Distinct().ToList();
            var nomes = string.Join(", ", lista.Select((_, i) => "@c" + i));
            var usuario = (_userState?.CurrentUser ?? "").Trim();
            if (usuario.Length == 0) usuario = "HELP";
            if (usuario.Length > 50) usuario = usuario[..50];

            void AddTitulos(SqlCommand c)
            {
                AddCodEmp(c);
                for (var i = 0; i < lista.Count; i++) c.Parameters.AddWithValue("@c" + i, lista[i]);
            }

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();
            using var tran = conn.BeginTransaction();

            try
            {
                var bloqueados = new List<string>();
                var vendas = new SortedSet<int>();
                var encontrados = 0;

                using (var cmd = new SqlCommand($@"
SELECT R.Codigo,
       ISNULL(R.CodVendaC, 0) AS CodVendaC,
       CASE WHEN V.Codigo IS NULL THEN 0 ELSE 1 END AS VendaExiste,
       CASE
         WHEN R.DataPagamento IS NOT NULL OR R.ValorPago IS NOT NULL THEN 'já está pago'
         WHEN ISNULL(R.CodOrdemServicoC, 0) <> 0 OR ISNULL(R.CodFaturamentoC, 0) <> 0
           OR ISNULL(R.CodDevolucaoC, 0) <> 0 OR ISNULL(R.CodTrocaC, 0) <> 0
              THEN 'veio de OS/faturamento/devolução/troca do ERP'
         WHEN ISNULL(CAST(R.CodBoletoBancario AS varchar(50)), '0') NOT IN ('', '0')
           OR ISNULL(LTRIM(RTRIM(CAST(R.NossoNumero AS varchar(100)))), '') <> ''
           OR ISNULL(LTRIM(RTRIM(CAST(R.IDTransacaoPIX AS varchar(200)))), '') <> ''
           OR ISNULL(CAST(R.PixCopiaECola AS varchar(10)), '') <> ''
              THEN 'tem boleto ou PIX gerado'
         WHEN V.Codigo IS NOT NULL AND (ISNULL(V.CodNotaFiscalC, 0) <> 0
              OR EXISTS (SELECT 1 FROM NotaFiscalC N WITH (NOLOCK) WHERE N.CodVendaC = V.Codigo)
              OR EXISTS (SELECT 1 FROM VendaSAT S WITH (NOLOCK) WHERE S.CodVendaC = V.Codigo))
              THEN 'a venda #' + CAST(V.Codigo AS varchar(20)) + ' tem nota fiscal/SAT'
         WHEN V.Codigo IS NOT NULL AND (ISNULL(V.CodOrdemServicoC, 0) <> 0 OR ISNULL(V.CodFaturamentoC, 0) <> 0
              OR ISNULL(V.CodTrocaC, 0) <> 0)
              THEN 'a venda #' + CAST(V.Codigo AS varchar(20)) + ' veio de OS/faturamento/troca'
         ELSE ''
       END AS Motivo
FROM ContaReceber R WITH (UPDLOCK)
LEFT JOIN VendaC V WITH (UPDLOCK) ON V.Codigo = R.CodVendaC AND V.CodEmp = R.CodEmp
WHERE R.CodEmp = @CodEmp AND R.Codigo IN ({nomes});", conn, tran))
                {
                    AddTitulos(cmd);
                    using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        encontrados++;
                        var motivo = reader["Motivo"]?.ToString() ?? "";
                        if (motivo.Length > 0) bloqueados.Add($"#{reader["Codigo"]} ({motivo})");
                        else if (Convert.ToInt32(reader["VendaExiste"]) == 1) vendas.Add(Convert.ToInt32(reader["CodVendaC"]));
                    }
                }

                if (encontrados != lista.Count)
                {
                    tran.Rollback();
                    return (false, "Algum título não foi encontrado (pode ter sido cancelado ou alterado no ERP). Atualize a lista.");
                }

                // A venda inteira sai junto: todos os títulos dela precisam estar selecionados
                var nomesVenda = string.Join(", ", vendas.Select((_, i) => "@v" + i));
                if (vendas.Count > 0)
                {
                    using var cmd = new SqlCommand($@"
SELECT R.CodVendaC, R.Codigo
FROM ContaReceber R WITH (UPDLOCK)
WHERE R.CodEmp = @CodEmp AND R.CodVendaC IN ({nomesVenda}) AND R.Codigo NOT IN ({nomes})
ORDER BY R.CodVendaC, R.Codigo;", conn, tran);
                    AddTitulos(cmd);
                    var iv = 0;
                    foreach (var v in vendas) cmd.Parameters.AddWithValue("@v" + iv++, v);
                    using var reader = await cmd.ExecuteReaderAsync();
                    var faltando = new Dictionary<int, List<int>>();
                    while (await reader.ReadAsync())
                    {
                        var v = Convert.ToInt32(reader["CodVendaC"]);
                        if (!faltando.TryGetValue(v, out var l)) faltando[v] = l = new List<int>();
                        l.Add(Convert.ToInt32(reader["Codigo"]));
                    }
                    foreach (var (v, titulos) in faltando)
                        bloqueados.Add($"venda #{v} (também tem o(s) título(s) {string.Join(", ", titulos.Select(t => "#" + t))}; selecione todos os títulos da venda)");
                }

                if (bloqueados.Count > 0)
                {
                    tran.Rollback();
                    return (false, "Nada foi cancelado. Não dá para cancelar: " + string.Join("; ", bloqueados) + ".");
                }

                async Task Executar(string sql, bool comVendas)
                {
                    using var c = new SqlCommand(sql, conn, tran);
                    AddTitulos(c);
                    c.Parameters.Add("@Usuario", SqlDbType.VarChar, 50).Value = usuario;
                    if (comVendas)
                    {
                        var i = 0;
                        foreach (var v in vendas) c.Parameters.AddWithValue("@v" + i++, v);
                    }
                    await c.ExecuteNonQueryAsync();
                }

                // 1) Registro dos títulos cancelados (igual ao ERP)
                await Executar($@"
INSERT INTO ContaReceberCancelamento
    (CodContaReceber, CodCliente, NomeCliente, Valor, ValorPago, DataMovimento, DataVencimento, DataPagamento,
     CodEmp, Observacao, TipoPagamento, CodVendaC, DataCancelamento, DataHoraCancelamento, UsuarioCancelamento, DebitoCredito)
SELECT R.Codigo, R.CodCliente, R.NomeCliente, R.Valor, R.ValorPago, R.DataMovimento, R.DataVencimento, R.DataPagamento,
       R.CodEmp, R.Observacao, R.TipoPagamento, R.CodVendaC, CAST(GETDATE() AS date), SYSDATETIME(), @Usuario, LEFT(R.DebitoCredito, 1)
FROM ContaReceber R
WHERE R.CodEmp = @CodEmp AND R.Codigo IN ({nomes});", false);

                if (vendas.Count > 0)
                {
                    // 2) Registro das vendas e dos itens cancelados (igual ao ERP)
                    await Executar($@"
INSERT INTO VendaCancelamentoC
    (CodVendaC, CodCliente, NomeCliente, SubTotal, Desconto, CodVendedor, Usuario, DataHora, CodNotaFiscalC,
     CodOrdemServicoC, Status, Terminal, Acrescimo, TotalVenda, UsuarioCancelamento, DataHoraCancelamento, CodEmp,
     DataCancelamento, CodCaixaC, EnviadoScanntech, LoteScanntech, DataMovimento, VendaEnviadaScanntechAnteriormente, EnviadoServidor)
SELECT V.Codigo, V.CodCliente, V.NomeCliente, V.SubTotal, V.Desconto, V.CodVendedor, V.Usuario, V.DataHora, V.CodNotaFiscalC,
       V.CodOrdemServicoC, V.Status, V.Terminal, V.Acrescimo, V.TotalVenda, @Usuario, SYSDATETIME(), V.CodEmp,
       CAST(GETDATE() AS date),
       (SELECT TOP 1 C.CodCaixaC FROM CaixaD C WHERE C.CodVenda = V.Codigo AND C.Tipo = 'VENDA'),
       V.EnviadoScanntech, V.LoteScanntech, V.DataMovimento,
       CASE WHEN V.EnviadoScanntech = 'S' THEN 'S' ELSE 'N' END, V.EnviadoServidor
FROM VendaC V
WHERE V.CodEmp = @CodEmp AND V.Codigo IN ({nomesVenda});

INSERT INTO VendaCancelamentoD
    (CodVendaC, CodProduto, NomeProduto, Quantidade, PrecoVenda, Unidade, Iten, CodEmp, PrecoTotal, PrecoCusto,
     DescontoTotal, AcrescimoTotal, CodigoBarras)
SELECT D.CodigoVendaC, D.CodProduto, D.NomeProduto, D.Quantidade, D.PrecoVenda, D.Unidade, D.Iten, D.CodEmp, D.PrecoTotal,
       D.PrecoCusto, D.DescontoTotal, D.AcrescimoTotal, D.CodigoBarras
FROM VendaD D
WHERE D.CodEmp = @CodEmp AND D.CodigoVendaC IN ({nomesVenda});", true);

                    // 3) Exclusão na ordem: VendaD → lançamento VENDA do caixa → VendaC
                    await Executar($@"
DELETE FROM VendaD WHERE CodEmp = @CodEmp AND CodigoVendaC IN ({nomesVenda});
DELETE FROM CaixaD WHERE Tipo = 'VENDA' AND CodVenda IN ({nomesVenda}) AND ISNULL(CodReceber, '') = '';
DELETE FROM VendaC WHERE CodEmp = @CodEmp AND Codigo IN ({nomesVenda});

-- Desconto de indicação aplicado nessas vendas: encerra (a venda não existe mais)
IF OBJECT_ID('dbo.IndicacaoDescontoVenda', 'U') IS NOT NULL
    UPDATE dbo.IndicacaoDescontoVenda
    SET Situacao = 'VENDA_EXCLUIDA', EncerradoEm = GETDATE(), EncerradoPor = @Usuario
    WHERE CodVendaC IN ({nomesVenda}) AND Situacao = 'ATIVO';", true);
                }

                // 4) Por fim, os títulos
                await Executar($@"
DELETE FROM ContaReceber
WHERE CodEmp = @CodEmp AND Codigo IN ({nomes})
  AND DataPagamento IS NULL AND ValorPago IS NULL;", false);

                tran.Commit();
                return (true, $"{lista.Count} título(s) cancelado(s)" +
                              (vendas.Count > 0 ? $" e {vendas.Count} venda(s) excluída(s) ({string.Join(", ", vendas.Select(v => "#" + v))})." : "."));
            }
            catch (Exception ex)
            {
                try { tran.Rollback(); } catch { }
                return (false, "Erro ao cancelar (nada foi alterado): " + ex.Message);
            }
        }

        public async Task<List<CobrancaClienteDto>> ListarClientesCobrancaAsync()
        {
            var lista = new List<CobrancaClienteDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var sql = @"
SELECT
    rec.CodCliente,
    rec.NomeCliente,
    ISNULL(cli.Apelido, '') AS Apelido,
    ISNULL(cli.Celular, '') AS Celular,
    SUM(rec.Valor) AS ValorTotal
FROM ContaReceber rec
INNER JOIN Cliente cli
    ON rec.CodCliente = cli.Codigo
   AND rec.CodEmp = cli.CodEmp
WHERE rec.CodEmp = @CodEmp
  AND rec.TipoPagamento = 'CRD'
  AND rec.DataVencimento <= GETDATE()
  AND rec.DataPagamento IS NULL
  AND rec.ValorPago IS NULL
GROUP BY rec.CodCliente, rec.NomeCliente, cli.Apelido, cli.Celular
ORDER BY ISNULL(NULLIF(cli.Apelido,''), rec.NomeCliente);";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                lista.Add(new CobrancaClienteDto
                {
                    CodCliente = Convert.ToInt32(reader["CodCliente"]),
                    NomeCliente = reader["NomeCliente"]?.ToString() ?? "",
                    Apelido = reader["Apelido"]?.ToString() ?? "",
                    Celular = reader["Celular"]?.ToString() ?? "",
                    ValorTotal = Convert.ToDecimal(reader["ValorTotal"])
                });
            }

            return lista;
        }

        public async Task<List<CobrancaTituloDto>> ListarTitulosCobrancaClienteAsync(int codCliente)
        {
            var lista = new List<CobrancaTituloDto>();

            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var sql = @"
SELECT
    CR.Codigo,
    CR.Valor,
    CR.DataMovimento,
    CR.DataVencimento,
    ISNULL(CLI.EmiteBoleto, 'N') AS EhBoleto,
    CAST(CASE WHEN DATALENGTH(CR.BoletoPdf) > 0 THEN 1 ELSE 0 END AS bit) AS TemBoletoPdf
FROM ContaReceber CR
INNER JOIN Cliente CLI
    ON CLI.Codigo = CR.CodCliente
   AND CLI.CodEmp = CR.CodEmp
WHERE CR.CodEmp = @CodEmp
  AND CR.TipoPagamento = 'CRD'
  AND CR.DataVencimento <= GETDATE()
  AND CR.DataPagamento IS NULL
  AND CR.ValorPago IS NULL
  AND CR.CodCliente = @CodCliente
ORDER BY CR.DataVencimento;";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);

            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                lista.Add(new CobrancaTituloDto
                {
                    Codigo = Convert.ToInt32(reader["Codigo"]),
                    Valor = Convert.ToDecimal(reader["Valor"]),
                    DataMovimento = Convert.ToDateTime(reader["DataMovimento"]),
                    DataVencimento = Convert.ToDateTime(reader["DataVencimento"]),
                    EhBoleto = reader["EhBoleto"]?.ToString() == "S",
                    TemBoletoPdf = reader["TemBoletoPdf"] is bool pdf && pdf
                });
            }

            return lista;
        }

        public async Task<MercadoPagoConfigDto?> ObterConfigMercadoPagoAsync()
        {
            using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync();

            var sql = @"
SELECT TOP 1
    ISNULL(TipoPIX, '')           AS TipoPIX,
    ISNULL(EmailMercadoPago, '')  AS EmailMercadoPago,
    ISNULL(CPFMercadoPago, '')    AS CPFMercadoPago,
    ISNULL(TokenMercadoPago, '')  AS TokenMercadoPago
FROM Cliente
WHERE CodEmp = @CodEmp
  AND TipoCliente = 'PIX'
  AND TipoPIX = 'MercadoPago';";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            using var reader = await cmd.ExecuteReaderAsync();

            if (await reader.ReadAsync())
            {
                return new MercadoPagoConfigDto
                {
                    TipoPIX = reader["TipoPIX"]?.ToString() ?? "",
                    EmailMercadoPago = reader["EmailMercadoPago"]?.ToString() ?? "",
                    CPFMercadoPago = reader["CPFMercadoPago"]?.ToString() ?? "",
                    TokenMercadoPago = reader["TokenMercadoPago"]?.ToString().Trim() ?? ""
                };
            }

            return null;
        }

        public async Task<string> GerarLinkPagamentoMercadoPagoAsync(
            decimal valor,
            string descricao,
            string emailPagador,
            string cpfPagador,
            string nomePagador,
            string token)
        {
            try
            {
                MercadoPago.Config.MercadoPagoConfig.AccessToken = token;

                var request = new MercadoPago.Client.Payment.PaymentCreateRequest
                {
                    TransactionAmount = valor,
                    Description = descricao,
                    PaymentMethodId = "pix",
                    DateOfExpiration = DateTime.Now.AddHours(24),
                    Payer = new MercadoPago.Client.Payment.PaymentPayerRequest
                    {
                        Email = emailPagador,
                        FirstName = nomePagador,
                        LastName = "Cliente",
                        Identification = new MercadoPago.Client.Common.IdentificationRequest
                        {
                            Type = "CPF",
                            Number = new string(cpfPagador.Where(char.IsDigit).ToArray())
                        }
                    }
                };

                var client = new MercadoPago.Client.Payment.PaymentClient();
                var payment = await client.CreateAsync(request);

                return payment?.PointOfInteraction?.TransactionData?.TicketUrl ?? "";
            }
            catch (Exception ex)
            {
                return $"ERRO:{ex.Message}";
            }
        }
    }
}
