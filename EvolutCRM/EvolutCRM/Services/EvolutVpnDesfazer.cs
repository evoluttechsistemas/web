using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.Json;

namespace EvolutCRM.Services;

// Desfazer das alterações em massa da Query.
// Os valores de antes foram guardados no Help (dbo.EvolutVPN_QueryDesfazer) no momento da alteração.
// UPDATE em massa → volta as colunas alteradas para o valor anterior, pela chave primária.
// DELETE em massa → insere de novo os registros (só as colunas que a Query pode ler; senhas e afins nunca foram guardadas).
public sealed partial class EvolutVpnService
{
    internal sealed record MassaFeita(long LogId, DateTime Quando, string Usuario, string Tabela, string Operacao, int Linhas,
        DateTime? Desfeito, string? DesfeitoPor);

    private sealed class LinhaDesfazer
    {
        public long LogId { get; set; }
        public string Tabela { get; set; } = "";
        public string Operacao { get; set; } = "";
        public string Colunas { get; set; } = "";
        public string Dados { get; set; } = "";
        public int Linhas { get; set; }
    }

    /// <summary>Últimas alterações em massa confirmadas neste servidor da loja.</summary>
    internal async Task<List<MassaFeita>> ListarMassa(Catalogo c, CancellationToken ct)
    {
        var a = c.Destino;
        await AutorizarQuery(a.Empresa, a.Usuario, QueryComando.Acao.Consultar, c.Ticket, a.Cliente, ct);
        await using var db = Abrir();
        if (await db.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT CASE WHEN OBJECT_ID(N'dbo.EvolutVPN_QueryDesfazer',N'U') IS NULL THEN 0 ELSE 1 END", commandTimeout: 5, cancellationToken: ct)) != 1)
            return new();
        var lista = await db.QueryAsync<MassaFeita>(new CommandDefinition("""
            SELECT TOP 15 d.LogId, CONVERT(datetime, d.CriadoUtc) AS Quando, l.Usuario, d.Tabela, d.Operacao, d.Linhas,
                   CONVERT(datetime, d.DesfeitoUtc) AS Desfeito, d.DesfeitoPor
            FROM dbo.EvolutVPN_QueryDesfazer d
            JOIN dbo.EvolutVPN_QueryLog l ON l.LogId = d.LogId
            WHERE l.CodEmp = @Empresa AND l.CodCliente = @Cliente AND l.DispositivoId = @Id AND l.Situacao = N'Confirmada'
            ORDER BY d.LogId DESC
            """, new { a.Empresa, a.Cliente, a.Id }, commandTimeout: 8, cancellationToken: ct));
        return lista.ToList();
    }

    /// <summary>Restaura os valores de antes de uma alteração em massa (uma vez só).</summary>
    internal async Task<string> DesfazerMassa(Catalogo c, long logId, CancellationToken ct)
    {
        var a = c.Destino;
        if (!EmUso.TryAdd(a.Id, 0)) throw new Aviso("Já há uma consulta neste servidor. Aguarde a conclusão.");
        try
        {
            await using var log = Abrir();
            var d = await log.QuerySingleOrDefaultAsync<LinhaDesfazer>(new CommandDefinition("""
                SELECT d.LogId, d.Tabela, d.Operacao, d.Colunas, d.Dados, d.Linhas
                FROM dbo.EvolutVPN_QueryDesfazer d
                JOIN dbo.EvolutVPN_QueryLog l ON l.LogId = d.LogId
                WHERE d.LogId = @logId AND d.DesfeitoUtc IS NULL AND l.Situacao = N'Confirmada'
                  AND l.CodEmp = @Empresa AND l.CodCliente = @Cliente AND l.DispositivoId = @Id
                  AND l.Banco = @Banco AND l.Instancia = @Instancia
                """, new { logId, a.Empresa, a.Cliente, a.Id, a.Banco, a.Instancia }, commandTimeout: 15, cancellationToken: ct))
                ?? throw new Aviso("Essa alteração não está disponível para desfazer (já foi desfeita ou é de outro servidor).");

            bool eraExclusao = d.Operacao == nameof(QueryComando.Acao.Excluir);
            await AutorizarQuery(a.Empresa, a.Usuario, eraExclusao ? QueryComando.Acao.Excluir : QueryComando.Acao.Alterar, c.Ticket, a.Cliente, ct);
            var (atual, cifra) = await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct);
            if (a != atual) throw new Aviso("Destino alterado. Feche e reabra a Query.");

            var colunas = JsonSerializer.Deserialize<string[]>(d.Colunas) ?? [];
            var linhas = JsonSerializer.Deserialize<List<string?[]>>(d.Dados) ?? new();
            if (colunas.Length == 0 || linhas.Count == 0 || linhas.Any(l => l.Length != colunas.Length))
                throw new Aviso("Os valores guardados dessa alteração estão incompletos. Nada foi feito.");

            await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
            await ConectarQuery(db, a, ct);
            var campos = await EstruturaQuery(db, a, d.Tabela, ct);
            if (campos.Length == 0) throw new Aviso($"A tabela {d.Tabela} não existe mais ou não está disponível.");
            string Real(string nome) => campos.FirstOrDefault(x => x.Nome.Equals(nome, StringComparison.OrdinalIgnoreCase))?.Nome
                ?? throw new Aviso($"A coluna {nome} não existe mais em {d.Tabela}. Nada foi feito.");
            var nomes = colunas.Select(Real).ToArray();
            string tabela = campos[0].Tabela;
            static string Id(string n) => "[" + n.Replace("]", "]]") + "]";
            string alvo = "[dbo]." + Id(tabela);

            string acao;
            if (eraExclusao)
            {
                // volta os registros excluídos: colunas graváveis + a identidade (com IDENTITY_INSERT)
                var identidade = await db.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT name FROM sys.identity_columns WHERE object_id = OBJECT_ID(@t)", new { t = "dbo." + Id(tabela) },
                    commandTimeout: 8, cancellationToken: ct));
                var usar = nomes.Select((n, i) => (n, i))
                    .Where(x => campos.First(cp => cp.Nome == x.n).Editavel || string.Equals(x.n, identidade, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                bool comIdentidade = identidade != null && usar.Any(x => string.Equals(x.n, identidade, StringComparison.OrdinalIgnoreCase));
                acao = (comIdentidade ? $"SET IDENTITY_INSERT {alvo} ON; " : "") +
                       $"INSERT {alvo} ({string.Join(",", usar.Select(x => Id(x.n)))}) SELECT {string.Join(",", usar.Select(x => "d.c" + x.i))} FROM #desfazer d; " +
                       "DECLARE @n int = @@ROWCOUNT; " +
                       (comIdentidade ? $"SET IDENTITY_INSERT {alvo} OFF; " : "") + "SELECT @n;";
            }
            else
            {
                // volta as colunas alteradas, achando cada registro pela chave primária
                var chaves = campos.Where(x => x.Chave).Select(x => x.Nome).ToArray();
                if (chaves.Length == 0 || !chaves.All(k => nomes.Contains(k, StringComparer.OrdinalIgnoreCase)))
                    throw new Aviso($"{d.Tabela} não tem chave primária guardada: não dá para desfazer automaticamente.");
                var valores = nomes.Select((n, i) => (n, i)).Where(x => !chaves.Contains(x.n, StringComparer.OrdinalIgnoreCase)).ToArray();
                var junta = chaves.Select(k => $"t.{Id(k)} = d.c{Array.FindIndex(nomes, n => n.Equals(k, StringComparison.OrdinalIgnoreCase))}");
                acao = $"UPDATE t SET {string.Join(",", valores.Select(x => $"t.{Id(x.n)} = d.c{x.i}"))} FROM {alvo} t JOIN #desfazer d ON {string.Join(" AND ", junta)}; SELECT @@ROWCOUNT;";
            }

            long novo = await db_IniciarDesfazer(log, a, tabela, logId, ct);
            bool marcado = false, confirmou = false;
            try
            {
                await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                var definicao = string.Join(",", nomes.Select((_, i) => $"c{i} nvarchar(max) COLLATE DATABASE_DEFAULT NULL"));
                await db.ExecuteAsync(new CommandDefinition($"CREATE TABLE #desfazer({definicao});", transaction: tx, commandTimeout: 10, cancellationToken: ct));

                // carrega os valores de antes em lotes (limite de 2.100 parâmetros por comando)
                int porLote = Math.Clamp(2000 / nomes.Length, 1, 1000); // VALUES aceita até 1.000 linhas
                for (int ini = 0; ini < linhas.Count; ini += porLote)
                {
                    var lote = linhas.Skip(ini).Take(porLote).ToList();
                    using var cmd = new SqlCommand { Connection = db, Transaction = tx, CommandTimeout = 30 };
                    var tuplas = new List<string>();
                    int p = 0;
                    foreach (var l in lote)
                    {
                        var nomesP = new List<string>();
                        foreach (var v in l)
                        {
                            var nomeP = "@v" + p++;
                            cmd.Parameters.Add(nomeP, SqlDbType.NVarChar, -1).Value = (object?)v ?? DBNull.Value;
                            nomesP.Add(nomeP);
                        }
                        tuplas.Add("(" + string.Join(",", nomesP) + ")");
                    }
                    cmd.CommandText = "INSERT #desfazer VALUES " + string.Join(",", tuplas) + ";";
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                int restaurados;
                using (var cmd = new SqlCommand("SET XACT_ABORT ON; " + acao, db, tx) { CommandTimeout = 60 })
                    restaurados = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

                // marca como desfeito no Help antes de confirmar na loja (não deixa desfazer duas vezes)
                marcado = await log.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.EvolutVPN_QueryDesfazer SET DesfeitoUtc = SYSUTCDATETIME(), DesfeitoPor = @Usuario, DesfeitoLogId = @novo
                    WHERE LogId = @logId AND DesfeitoUtc IS NULL
                    """, new { a.Usuario, novo, logId }, commandTimeout: 10, cancellationToken: ct)) == 1;
                if (!marcado) throw new Aviso("Essa alteração já foi desfeita por outra pessoa.");

                ct.ThrowIfCancellationRequested();
                await tx.CommitAsync(CancellationToken.None);
                confirmou = true;
                try { await FecharLog(log, novo, "Confirmada", restaurados); } catch (SqlException) { }
                string oque = eraExclusao ? "registro(s) excluído(s) voltaram" : "registro(s) voltaram ao valor anterior";
                return restaurados == linhas.Count
                    ? $"Desfeito: {restaurados:N0} {oque}. Log {novo}."
                    : $"Desfeito: {restaurados:N0} de {linhas.Count:N0} {oque} (os outros não existem mais na loja). Log {novo}.";
            }
            catch (Exception e)
            {
                if (marcado && !confirmou)
                    try { await log.ExecuteAsync("UPDATE dbo.EvolutVPN_QueryDesfazer SET DesfeitoUtc=NULL,DesfeitoPor=NULL,DesfeitoLogId=NULL WHERE LogId=@logId AND DesfeitoLogId=@novo", new { logId, novo }, commandTimeout: 5); } catch (SqlException) { }
                try { await FecharLog(log, novo, "Não concluída", null); } catch (SqlException) { }
                if (e is SqlException s)
                    throw new Aviso(s.Number is 2627 or 2601
                        ? "Já existe na loja um registro com a mesma chave de um dos excluídos. Nada foi desfeito."
                        : $"A loja recusou o desfazer (SQL {s.Number}). Nada foi alterado.");
                throw;
            }
        }
        finally { EmUso.TryRemove(a.Id, out _); }
    }

    private static async Task<long> db_IniciarDesfazer(SqlConnection log, DestinoQuery a, string tabela, long logId, CancellationToken ct) =>
        await log.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT dbo.EvolutVPN_QueryLog(CodEmp,CodCliente,DispositivoId,Usuario,Banco,Instancia,Ip,Operacao,Tabela,ComandoHash,Motivo,Situacao)
            VALUES(@Empresa,@Cliente,@Id,@Usuario,@Banco,@Instancia,@Ip,N'Desfazer',@tabela,@hash,@motivo,N'Iniciada');
            SELECT CONVERT(bigint,SCOPE_IDENTITY());
            """, new { a.Empresa, a.Cliente, a.Id, a.Usuario, a.Banco, a.Instancia, a.Ip, tabela, hash = ResumoQuery("desfazer:" + logId), motivo = $"Desfazer alteração em massa do log {logId}" },
            commandTimeout: 5, cancellationToken: ct));
}
