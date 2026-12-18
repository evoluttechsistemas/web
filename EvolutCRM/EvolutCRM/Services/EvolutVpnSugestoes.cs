using Dapper;
using EvolutTech.Comercial;

namespace EvolutCRM.Services;

// Sugestões do editor da Query (autocompletar como no Management Studio).
// Só devolve o que a Query já aceita: as tabelas do banco da loja e as colunas que passam
// pelo mesmo filtro da execução (FiltrarCampos: sem senhas, tokens, certificados etc.).
// Só lê nomes de tabelas e colunas do SQL Server da loja; nenhum dado de cliente.
public sealed partial class EvolutVpnService
{
    /// <summary>Tabelas mais usadas (para sugerir antes de ler a estrutura da loja; depois vêm todas).</summary>
    internal static string[] TabelasSugeridas => TabelasQuery.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToArray();

    private const string EsquemaSugestoesSql = """
        SET LOCK_TIMEOUT 4000;
        SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 1 ELSE 0 END;
        SELECT t.name Tabela,c.name Nome,ty.name Tipo,
          CONVERT(bit,CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END) Chave,
          CONVERT(bit,CASE WHEN c.is_identity=0 AND c.is_computed=0 AND c.system_type_id<>189 THEN 1 ELSE 0 END) Editavel,CONVERT(int,c.max_length) Bytes,
          CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM sys.foreign_key_columns f WHERE f.parent_object_id=c.object_id AND f.parent_column_id=c.column_id) THEN 1 ELSE 0 END) Vinculo
        FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
        JOIN sys.columns c ON c.object_id=t.object_id
        JOIN sys.types ty ON ty.user_type_id=c.user_type_id
        LEFT JOIN (SELECT i.object_id,k.column_id FROM sys.indexes i JOIN sys.index_columns k
              ON k.object_id=i.object_id AND k.index_id=i.index_id WHERE i.is_primary_key=1 AND k.key_ordinal>0) pk
            ON pk.object_id=t.object_id AND pk.column_id=c.column_id
        WHERE s.name='dbo' AND t.is_ms_shipped=0
        ORDER BY t.name,c.column_id;
        """;

    /// <summary>Colunas de cada tabela da loja, na ordem do banco (tabela → colunas).</summary>
    internal async Task<Dictionary<string, string[]>> SugestoesQuery(Catalogo catalogo, CancellationToken ct)
    {
        var a = catalogo.Destino;
        await AutorizarQuery(a.Empresa, a.Usuario, QueryComando.Acao.Consultar, catalogo.Ticket, a.Cliente, ct);
        var (atual, cifra) = await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct);
        if (a != atual) throw new Aviso("Destino alterado. Feche e reabra a Query.");

        await using var db = BancoLoja.Criar(a.Ip, a.Banco, 1433, a.Id, cifra, a.Instancia);
        await ConectarQuery(db, a, ct);

        using var dados = await db.QueryMultipleAsync(new CommandDefinition(EsquemaSugestoesSql,
            new { a.Banco, a.Instancia }, commandTimeout: 25, cancellationToken: ct));
        if (await dados.ReadSingleAsync<int>() != 1) throw new Aviso("Banco ou instância diferente da configuração do Help.");

        return FiltrarCampos(await dados.ReadAsync<QueryComando.Campo>())
            .GroupBy(c => c.Tabela, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Nome).ToArray(), StringComparer.OrdinalIgnoreCase);
    }
}
