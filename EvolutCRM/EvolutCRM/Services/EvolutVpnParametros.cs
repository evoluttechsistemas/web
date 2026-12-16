using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

public sealed partial class EvolutVpnService
{
    internal sealed record ParamLoja(long Codigo, long CodEmp, string Parametro, string? Valor, string? Grupo, string? Descricao);
    internal sealed record PaginaParam(List<ParamLoja> Itens, string[] Grupos, bool Mais);
    internal sealed record RevisaoParam(DestinoQuery Alvo, ParamLoja Origem, string Valor, bool Replicar, ParamLoja[] Linhas, DateTime Validade);

    // Leitura específica, sem permitir acesso livre à tabela pelo editor SQL.
    private const string ColunasParam = """
        CONVERT(bigint,Codigo) Codigo, CONVERT(bigint,CodEmp) CodEmp, Parametro,
        CONVERT(nvarchar(2001),Valor) Valor, Grupo, CONVERT(nvarchar(1200),Descricao) Descricao
        """;
    private static bool Protegido(string nome) => Regex.IsMatch(
        Regex.Replace(nome, @"[^\p{L}\d]", ""),
        "senha|password|token|segredo|chaveprivada|certificado|credencial|secret|apikey|chaveapi|conexao|chavepix|cartao|biometr|assinatura",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal Task<PaginaParam> ListarParametros(Catalogo c,string busca,string grupo,int pagina,CancellationToken ct)
    {
        if(busca.Length>120 || pagina<0 || pagina>10000)throw new Aviso("Confira o filtro dos parâmetros.");
        return OperarParametros<PaginaParam>(c,QueryComando.Acao.Consultar, $"{grupo}|{busca}|{pagina}",null,"",async (db,tx)=>{
            const string sql = """
                SELECT DISTINCT Grupo FROM dbo.ParametroDinamico WHERE Grupo IS NOT NULL ORDER BY Grupo;
                SELECT TOP (51) Codigo,CodEmp,Parametro,Valor,Grupo,Descricao FROM (
                    SELECT 
                """ + " " + ColunasParam + """
                    ,ROW_NUMBER() OVER(ORDER BY Parametro,CodEmp,Codigo) AS Pos
                    FROM dbo.ParametroDinamico
                    WHERE (@grupo=N'' OR Grupo=@grupo) AND CHARINDEX(@busca,Parametro)>0
                ) AS p WHERE Pos>@inicio ORDER BY Pos
                """;
            using var res=await db.QueryMultipleAsync(new CommandDefinition(sql,new{grupo,busca=busca.Trim(),inicio=pagina*50},tx,8,cancellationToken:ct));
            var grupos=(await res.ReadAsync<string>()).Where(x=>!string.IsNullOrWhiteSpace(x)).ToArray();
            var linhas=(await res.ReadAsync<ParamLoja>()).ToList();
            var itens=linhas.Take(50).Where(x=>!Protegido(x.Parametro)).ToList();
            return (new PaginaParam(itens,grupos,linhas.Count>50),itens.Count);
        },ct);
    }

    internal Task<RevisaoParam> RevisarParametro(Catalogo c,ParamLoja origem,string valor,bool replicar,CancellationToken ct)
        => OperarParametros<RevisaoParam>(c,QueryComando.Acao.Alterar,$"{origem.Codigo}|{origem.CodEmp}|{origem.Parametro}|{replicar}|{valor}",null,"",
            async (db,tx)=>{
                var linhas=await ConferirParametros(db,tx,origem,valor,replicar,ct);
                return (new RevisaoParam(c.Destino,origem,valor,replicar,linhas,DateTime.UtcNow.AddMinutes(2)),linhas.Length);
            },ct);

    private static async Task<ParamLoja[]> ConferirParametros(SqlConnection db,SqlTransaction? tx,ParamLoja origem,string valor,bool replicar,CancellationToken ct)
    {
        if(Protegido(origem.Parametro)||valor.Length>2000)throw new Aviso("Parâmetro protegido ou valor muito longo.");
        var sql="SELECT TOP (201) "+ColunasParam+"""
             FROM dbo.ParametroDinamico WHERE Parametro=@Parametro
             AND (@replicar=1 OR (Codigo=@Codigo AND CodEmp=@CodEmp)) ORDER BY CodEmp,Codigo
            """;
        var linhas=(await db.QueryAsync<ParamLoja>(new CommandDefinition(sql,new{origem.Parametro,origem.Codigo,origem.CodEmp,replicar},tx,8,cancellationToken:ct))).ToArray();
        if(linhas.Length>200 || linhas.Any(x=>x.Valor?.Length>2000 || x.Parametro!=origem.Parametro)
            || !linhas.Contains(origem) || linhas.Select(x=>x.CodEmp).Distinct().Count()!=linhas.Length)
            throw new Aviso("Confira os registros. Há alteração, duplicidade, valor extenso ou mais de 200 empresas. Pesquise novamente.");
        return linhas;
    }

    internal Task<string> GravarParametro(Catalogo c,RevisaoParam r,string motivo,CancellationToken ct)
    {
        if(r.Alvo!=c.Destino || r.Validade<DateTime.UtcNow || motivo.Trim().Length is <5 or >200)
            throw new Aviso("Confira o motivo e faça uma nova revisão.");
        var p=r.Origem;
        return OperarParametros<string>(c,QueryComando.Acao.Alterar,$"{p.Codigo}|{p.CodEmp}|{p.Parametro}|{r.Replicar}|{r.Valor}",r,motivo.Trim(),
            async (db,tx)=>{
                var atuais=await ConferirParametros(db,tx,p,r.Valor,r.Replicar,ct);
                if(!atuais.SequenceEqual(r.Linhas))throw new Aviso("Os parâmetros mudaram. Pesquise novamente.");
                const string sql="""
                    IF EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID('dbo.ParametroDinamico') AND is_disabled=0 AND is_instead_of_trigger=1)
                        SELECT -1;
                    ELSE BEGIN
                        UPDATE dbo.ParametroDinamico SET Valor=@Valor WHERE Parametro=@Parametro
                            AND (@Replicar=1 OR (Codigo=@Codigo AND CodEmp=@CodEmp));
                        SELECT @@ROWCOUNT;
                    END
                    """;
                int n=await db.ExecuteScalarAsync<int>(new CommandDefinition(sql,new{r.Valor,p.Parametro,p.Codigo,p.CodEmp,r.Replicar},tx,8,cancellationToken:ct));
                if(n!=atuais.Length)throw new Aviso("Quantidade inesperada de registros. Alteração cancelada.");
                return ($"Valor atualizado em {n} registro(s).",n);
            },ct);
    }

    private async Task<T> OperarParametros<T>(Catalogo c,QueryComando.Acao acao,string hashEntrada,RevisaoParam? revisao,string motivo,
        Func<SqlConnection,SqlTransaction?,Task<(T valor,int total)>> operar,CancellationToken ct)
    {
        var a=c.Destino;
        bool gravar=revisao!=null;
        if(!EmUso.TryAdd(a.Id,0))throw new Aviso("Aguarde a conclusão da consulta em andamento.");
        try{
            await AutorizarQuery(a.Empresa,a.Usuario,acao,c.Ticket,a.Cliente,ct);
            var (atual,cifra)=await ResolverQuery(a.Empresa,a.Cliente,a.Id,a.Usuario,ct);
            if(atual!=a)throw new Aviso("Destino alterado. Reabra a Query.");
            await using var db=BancoLoja.Criar(a.Ip,a.Banco,a.Porta,a.Id,cifra,a.Instancia);
            await ConectarQuery(db,a,ct);
            if(await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SET LOCK_TIMEOUT 4000;
                SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia
                    AND OBJECT_ID(N'dbo.ParametroDinamico',N'U') IS NOT NULL THEN 1 ELSE 0 END
                """,new{a.Banco,a.Instancia},commandTimeout:8,cancellationToken:ct))!=1)
                throw new Aviso("Confira o banco, a instância e a tabela ParametroDinamico da loja.");
            await using var log=Abrir();
            long id=await IniciarLog(log,a,"ParametroDinamico",acao,hashEntrada,motivo,gravar,ct);
            bool commit=false;
            try{
                await using var tx=gravar?(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct):null;
                var (valor,total)=await operar(db,tx);
                if(tx!=null){
                    await AutorizarQuery(a.Empresa,a.Usuario,QueryComando.Acao.Alterar,c.Ticket,a.Cliente,ct);
                    if((await ResolverQuery(a.Empresa,a.Cliente,a.Id,a.Usuario,ct)).alvo!=a || revisao!.Validade<DateTime.UtcNow)
                        throw new Aviso("Destino alterado ou revisão expirada.");
                    ct.ThrowIfCancellationRequested();
                    commit=true;
                    await tx.CommitAsync(CancellationToken.None);
                }
                if(await FecharLog(log,id,gravar?"Confirmada":"Concluída",total)!=1)throw new Aviso("Confira a auditoria.");
                return valor;
            }catch{
                try{await FecharLog(log,id,commit?"Verificar confirmação":"Não concluída",null);}catch(SqlException){}
                if(commit)throw new Aviso($"Confira o valor antes de repetir a operação. Log {id}.");
                throw;
            }
        }finally{EmUso.TryRemove(a.Id,out _);}
    }
}

