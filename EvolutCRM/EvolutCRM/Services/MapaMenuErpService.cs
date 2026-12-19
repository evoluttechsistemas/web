using EvolutCRM.Models;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

internal record VinculoMenu(int Tutorial, string Referencia, byte[] Revisao);
internal sealed class MapaMenuErpService(IConfiguration config, UserState estado, AdminService admin)
{
    internal async Task<string> AutorizarAsync(int empresa)
    {
        var usuario = estado.CurrentUser?.Trim().ToUpperInvariant();
        if (empresa <= 0 || empresa != estado.CurrentCompanyId || string.IsNullOrEmpty(usuario)
            || !(await admin.GetPermissoesUsuarioAsync(usuario)).Contains("DOCUMENTACOES_EDITAR"))
            throw new UnauthorizedAccessException();
        return usuario;
    }

    private SqlConnection Conexao() => new(config.GetConnectionString("Connection")
        ?? config.GetConnectionString("ConexaoPadrao") ?? config.GetConnectionString("EvolutCRM"));

    internal async Task<Dictionary<string,VinculoMenu>> ListarAsync(int empresa)
    {
        await AutorizarAsync(empresa);
        await using var con = Conexao();
        await con.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT Evento, CodTutorial, PermissaoReferencia, Revisao
            FROM dbo.DocumentacaoMenuERP WHERE CodEmp = @empresa
            """, con);
        cmd.Parameters.AddWithValue("@empresa", empresa);
        await using var rd = await cmd.ExecuteReaderAsync();
        var mapa = new Dictionary<string,VinculoMenu>();
        while (await rd.ReadAsync())
            mapa[rd.GetString(0)] = new(rd.GetInt32(1), rd.GetString(2), (byte[])rd[3]);
        return mapa;
    }

    // A referência é apenas uma anotação para revisão. Não concede acesso no ERP.
    internal async Task SalvarAsync(int empresa, string evento, int tutorial, string referencia, byte[]? revisao)
    {
        var usuario = await AutorizarAsync(empresa);
        if (!ItemMenuErp.Todos.Any(i => i.Evento == evento && !i.SomenteSuporte) || referencia.Length > 200 || tutorial < 0)
            throw new ArgumentException();

        await using var con = Conexao();
        await con.OpenAsync();
        using var cmd = new SqlCommand("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF @tutorial <> 0 AND NOT EXISTS (
                SELECT 1 FROM dbo.DocumentacaoTutorial WITH (HOLDLOCK)
                WHERE Codigo = @tutorial AND CodEmp = @empresa AND Visibilidade = 'P')
            BEGIN
                ROLLBACK TRANSACTION;
                SELECT 0;
                RETURN;
            END;
            IF @tutorial = 0
                DELETE FROM dbo.DocumentacaoMenuERP
                WHERE CodEmp = @empresa AND Evento = @evento AND Revisao = @revisao;
            ELSE IF @revisao IS NULL
                INSERT dbo.DocumentacaoMenuERP (CodEmp, Evento, CodTutorial, PermissaoReferencia, AlteradoPor)
                VALUES (@empresa, @evento, @tutorial, @ref, @usuario);
            ELSE
                UPDATE dbo.DocumentacaoMenuERP SET CodTutorial = @tutorial, PermissaoReferencia = @ref,
                    AlteradoPor = @usuario, AlteradoEm = GETDATE()
                WHERE CodEmp = @empresa AND Evento = @evento AND Revisao = @revisao;
            SELECT @@ROWCOUNT;
            COMMIT TRANSACTION;
            """, con);
        cmd.Parameters.AddWithValue("@empresa", empresa);
        cmd.Parameters.AddWithValue("@usuario", usuario);
        cmd.Parameters.AddWithValue("@evento", evento);
        cmd.Parameters.AddWithValue("@tutorial", tutorial);
        cmd.Parameters.AddWithValue("@ref", referencia.Trim());
        cmd.Parameters.Add("@revisao", System.Data.SqlDbType.Binary, 8).Value = (object?)revisao ?? DBNull.Value;
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException();
    }
    internal async Task<List<PerguntaEli>> PerguntasAsync(bool resolvidas)
    {
        await AutorizarAsync(2);
        await using var con = Conexao();
        await con.OpenAsync();
        using var cmd = new SqlCommand("""
            SELECT Codigo, Pergunta, Motivo, Ocorrencias, UltimaEm
              FROM dbo.EliPerguntaSemResposta
             WHERE CodEmp=2 AND ((@status=0 AND ResolvidaEm IS NULL) OR (@status=1 AND ResolvidaEm IS NOT NULL))
             ORDER BY Ocorrencias DESC, UltimaEm DESC, Codigo
            """, con);
        cmd.Parameters.AddWithValue("@status", resolvidas);
        await using var rd = await cmd.ExecuteReaderAsync();
        var lista = new List<PerguntaEli>();
        while (await rd.ReadAsync())
            lista.Add(new(rd.GetInt32(0),rd.GetString(1),rd.GetString(2),rd.GetInt32(3),rd.GetDateTime(4)));
        return lista;
    }

    internal async Task AlterarPerguntaAsync(PerguntaEli item, bool resolver)
    {
        await AutorizarAsync(2);
        await using var con = Conexao();
        await con.OpenAsync();
        using var cmd = new SqlCommand("""
            UPDATE dbo.EliPerguntaSemResposta
               SET ResolvidaEm = CASE WHEN @resolver=1 THEN GETDATE() ELSE NULL END
             WHERE CodEmp=2 AND Codigo=@id AND Ocorrencias=@quantidade
            """, con);
        cmd.Parameters.AddWithValue("@id", item.Id);
        cmd.Parameters.AddWithValue("@quantidade", item.Quantidade);
        cmd.Parameters.AddWithValue("@resolver", resolver);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException();
    }

}

internal record PerguntaEli(int Id, string Texto, string Motivo, int Quantidade, DateTime Ultima);
