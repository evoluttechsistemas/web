using System.Data;
using Dapper;
using EvolutCRM.Models;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

public sealed class RecuperacaoLeadService(IConfiguration config, UserState state, AdminService admin)
{
    private readonly string _connection = config.GetConnectionString("Connection") ?? "";

    public async Task<IReadOnlyList<RecuperacaoLead>> ListarAsync(DateTime desde)
    {
        var (empresa, _) = await AutorizarAsync(false);
        const string sql = """
            SELECT c.Codigo,
                   COALESCE(NULLIF(LTRIM(RTRIM(c.NomeCliente)), ''), c.Descricao, '') AS Nome,
                   ISNULL(c.UsuarioCard, '') AS Responsavel,
                   ISNULL(c.Celular, '') AS Celular,
                   ISNULL(c.TelefoneWhatsApp, '') AS TelefoneWhatsApp,
                   ISNULL(c.Funil, '') AS Funil,
                   ISNULL(c.Status, '') AS StatusCard,
                   ISNULL(CONVERT(nvarchar(500), c.MotivoPerdido), '') AS MotivoPerdido,
                   COALESCE(r.DataPerda, c.DataFinalizacao, c.DataCriacao) AS DataPerda,
                   ISNULL(ultima.Texto, '') AS UltimaResposta,
                   ultima.DataHora AS DataUltimaResposta,
                   ISNULL(r.Situacao, 'Pendente') AS Situacao,
                   ISNULL(r.ProximoPasso, '') AS ProximoPasso,
                   r.DataRetorno, r.AlteradoEm, r.AlteradoPor, r.Versao
            FROM dbo.CRMC c
            LEFT JOIN dbo.CRMRecuperacaoLead r ON r.CodEmp = c.CodEmp AND r.CodCRMC = c.Codigo
            OUTER APPLY (
                SELECT TOP (1) LEFT(CONVERT(nvarchar(max), a.Anotacao), 280) AS Texto, a.DataHora
                FROM dbo.CRMAnotacao a
                WHERE a.CodCRMC = c.Codigo
                  AND (a.CodEmp = c.CodEmp OR a.CodEmp IS NULL)
                  AND a.EnvioCliente = 'S'
                  AND ISNULL(a.MensagemExcluida, 'N') <> 'S'
                  AND ISNULL(a.StatusWhatsApp, '') NOT IN ('interno', 'failed')
                  AND LEN(LTRIM(RTRIM(CONVERT(nvarchar(max), a.Anotacao)))) > 0
                  AND a.Anotacao NOT LIKE N'Iniciou conversa pelo WhatsApp%'
                  AND a.Anotacao NOT LIKE N'WhatsApp visualizado%'
                  AND a.Anotacao NOT LIKE N'%? = %'
                  AND a.Anotacao NOT LIKE N'CIPHERTEXT%'
                  AND a.Anotacao NOT LIKE N'%cliente enviou uma mensagem do tipo%'
                ORDER BY a.DataHora DESC, a.Codigo DESC
            ) ultima
            WHERE c.CodEmp = @empresa
              AND (r.CodCRMC IS NOT NULL OR
                  (c.Status = 'PERDIDO' AND COALESCE(c.DataFinalizacao, c.DataCriacao) >= @desde))
            ORDER BY COALESCE(r.DataPerda, c.DataFinalizacao, c.DataCriacao) DESC, c.Codigo DESC;
            """;
        using var con = new SqlConnection(_connection);
        return (await con.QueryAsync<RecuperacaoLead>(sql, new { empresa, desde = desde.Date })).AsList();
    }

    public async Task SalvarAsync(int codigo, byte[]? versao, string situacao, DateTime? dataRetorno, string proximoPasso)
    {
        var (empresa, usuario) = await AutorizarAsync(true);
        proximoPasso = proximoPasso.Trim();
        if (!RecuperacaoLead.Situacoes.ContainsKey(situacao) || proximoPasso.Length > 500)
            throw new ArgumentException("Confira a situação e o próximo passo (até 500 caracteres).");
        if (situacao is "Aguardando" or "Retomar" or "Reaberta")
        {
            if (!dataRetorno.HasValue || proximoPasso.Length == 0)
                throw new ArgumentException("Informe a data de retorno e o próximo passo.");
        }
        if (situacao == "Encerrada" && proximoPasso.Length == 0)
            throw new ArgumentException("Registre o desfecho para encerrar.");

        using var con = new SqlConnection(_connection);
        await con.OpenAsync();
        using var tx = con.BeginTransaction(IsolationLevel.ReadCommitted);
        var parametros = new
        {
            empresa, usuario, codigo, versao, situacao, proximoPasso,
            dataRetorno = situacao == "Encerrada" ? null : dataRetorno?.Date
        };
        const string carregarCard = """
            SELECT Status, COALESCE(DataFinalizacao, DataCriacao) AS DataPerda
            FROM dbo.CRMC WITH (UPDLOCK, HOLDLOCK) WHERE CodEmp = @empresa AND Codigo = @codigo;
            """;
        var card = await con.QuerySingleOrDefaultAsync<CardAtual>(carregarCard, parametros, tx);
        if (card is null)
            throw new InvalidOperationException("Card indisponível na empresa atual.");

        const string carregarVersao = """
            SELECT Versao FROM dbo.CRMRecuperacaoLead WITH (UPDLOCK, HOLDLOCK)
            WHERE CodEmp = @empresa AND CodCRMC = @codigo;
            """;
        var atual = await con.QuerySingleOrDefaultAsync<byte[]>(carregarVersao, parametros, tx);
        if ((atual is null) != (versao is null) || (atual is not null && !atual.SequenceEqual(versao!)))
            throw new InvalidOperationException("Outro usuário atualizou este lead. Atualize a fila antes de editar.");
        if (atual is null && !EhStatus(card.Status, "PERDIDO"))
            throw new InvalidOperationException("O card já saiu de Perdido. Atualize a fila.");
        if (situacao == "Reaberta" && !EhStatus(card.Status, "PERDIDO") && !EhStatus(card.Status, "ABERTO"))
            throw new InvalidOperationException("O status atual do card não permite a reabertura por esta fila.");

        if (atual is null)
        {
            const string inserir = """
                INSERT dbo.CRMRecuperacaoLead (CodEmp, CodCRMC, DataPerda, Situacao, DataRetorno,
                    ProximoPasso, AlteradoPor, AlteradoEm)
                VALUES (@empresa, @codigo, @dataPerda, @situacao, @dataRetorno,
                    @proximoPasso, @usuario, GETDATE());
                """;
            var novos = new DynamicParameters(parametros);
            novos.Add("dataPerda", card.DataPerda, DbType.DateTime);
            await con.ExecuteAsync(inserir, novos, tx);
        }
        else
        {
            const string atualizar = """
                UPDATE dbo.CRMRecuperacaoLead
                SET Situacao = @situacao, DataRetorno = @dataRetorno, ProximoPasso = @proximoPasso,
                    AlteradoPor = @usuario, AlteradoEm = GETDATE()
                WHERE CodEmp = @empresa AND CodCRMC = @codigo;
                """;
            await con.ExecuteAsync(atualizar, parametros, tx);
        }

        if (situacao == "Reaberta" && EhStatus(card.Status, "PERDIDO"))
        {
            const string reabrir = """
                UPDATE dbo.CRMC
                SET Status = 'ABERTO', DataFinalizacao = NULL,
                    UsuarioCard = CASE WHEN NULLIF(LTRIM(RTRIM(UsuarioCard)), '') IS NULL THEN @usuario ELSE UsuarioCard END,
                    DataHoraUltimaGravacao = GETDATE(), UsuarioUltimaGravacao = @usuario
                WHERE CodEmp = @empresa AND Codigo = @codigo AND Status = 'PERDIDO';
                """;
            if (await con.ExecuteAsync(reabrir, parametros, tx) != 1)
                throw new InvalidOperationException("O card mudou de situação. Atualize a fila.");
        }
        tx.Commit();
    }

    private async Task<(int Empresa, string Usuario)> AutorizarAsync(bool editar)
    {
        var empresa = state.CurrentCompanyId;
        var usuario = state.CurrentUser.Trim();
        if (!state.IsReady || empresa <= 0 || usuario.Length == 0)
            throw new UnauthorizedAccessException("Sessão comercial indisponível.");
        var permissoes = await admin.GetPermissoesUsuarioAsync(usuario);
        if (empresa != state.CurrentCompanyId || usuario != state.CurrentUser.Trim() ||
            !permissoes.Contains("COMERCIAL_ACESSAR") || (editar && !permissoes.Contains("CRM_CLIENTES_EDITAR")))
            throw new UnauthorizedAccessException("Seu usuário não tem permissão para esta ação.");
        return (empresa, usuario);
    }

    private static bool EhStatus(string? atual, string esperado) =>
        string.Equals(atual?.Trim(), esperado, StringComparison.OrdinalIgnoreCase);

    private sealed class CardAtual
    {
        public string? Status { get; set; }
        public DateTime? DataPerda { get; set; }
    }
}
