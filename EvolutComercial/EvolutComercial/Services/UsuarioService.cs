using System.Data;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Services;

public sealed record IdentidadeComercial(int Codigo, int CodVendedor, string Usuario, string CNPJ, string Vinculo);
internal sealed record ServidorComercial(string Ip, string Banco, string Instancia,int Id,byte[]? Cifra);
public sealed class LoginIndisponivel : Exception { }

public sealed partial class UsuarioService(ILogger<UsuarioService> log, IConfiguration config)
{
    // A conexão configurada usa as mesmas tabelas do Help. Sem ela, preserva o acesso
    // integrado das instalações que têm apenas EXECUTE no procedimento da central.
    private const string CentralSql = """
        ;WITH candidatos AS (
            SELECT r.CodCliente,ip.Ip,b.Banco,b.Instancia,d.DispositivoId,b.SenhaProtegida,
                CASE WHEN v.Liberado=1 AND cr.AplicadaUtc IS NOT NULL AND b.Ativo=1
                     AND b.Cnpj=@cnpj AND b.Porta=1433 THEN 1 ELSE 0 END AS Disponivel,
                COUNT(*) OVER () AS Quantidade
            FROM dbo.EvolutVPN_Rede r
            JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente
            JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId AND d.Tipo='Servidor'
            LEFT JOIN dbo.EvolutVPN_EnderecoIP ip ON ip.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_CentralEstado v ON v.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_Credencial cr ON cr.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_Comercial b ON b.DispositivoId=d.DispositivoId AND b.RedeId=r.RedeId
            WHERE ISNULL(c.Inativo,'N')<>'S'
              AND REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),'/',''),'-',''),' ','')=@cnpj
        )
        SELECT CodCliente,Ip,Disponivel,Banco,Instancia,DispositivoId,SenhaProtegida
        FROM candidatos WHERE Quantidade=1 AND Disponivel=1;
        """;

    internal static SqlCommand ComandoCentral(SqlConnection db,string? conexao,string cnpj)
    {
        bool viaHelp=!string.IsNullOrWhiteSpace(conexao);
        var opcoes=viaHelp ? new SqlConnectionStringBuilder(conexao) : new SqlConnectionStringBuilder
        {
            DataSource=@"lpc:"+Environment.MachineName+@"\EVOLUTTECH",
            InitialCatalog="Evolut",IntegratedSecurity=true,Encrypt=SqlConnectionEncryptOption.Optional
        };
        if(string.IsNullOrWhiteSpace(opcoes.DataSource) || string.IsNullOrWhiteSpace(opcoes.InitialCatalog))
            throw new InvalidOperationException("Conexão do Help incompleta.");
        opcoes.PersistSecurityInfo=false;
        opcoes.ConnectTimeout=5;
        opcoes.ConnectRetryCount=0;
        opcoes.ApplicationName="EvolutComercial.Central";
        db.ConnectionString=opcoes.ConnectionString;
        var cmd=new SqlCommand(viaHelp ? CentralSql : "dbo.EvolutComercial_ResolverServidorVPN",db)
        {
            CommandType=viaHelp ? CommandType.Text : CommandType.StoredProcedure,CommandTimeout=5
        };
        cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=cnpj;
        return cmd;
    }
    private const string UsuarioAtivo = """
        FROM dbo.Usuario u
        JOIN dbo.Empresa e ON ISNULL(u.CodEmp,0)=0 OR u.CodEmp=e.Codigo
        WHERE u.Inativo='N' AND ISNULL(e.Inativo,'N')='N'
          AND REPLACE(REPLACE(REPLACE(REPLACE(e.CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj
          AND u.Usuario=@nome AND @@SERVICENAME=@instancia
          AND (SELECT COUNT(*) FROM dbo.ParametroDinamico
               WHERE CodEmp=0 AND Parametro='UTILIZA_COMERCIAL_NUVEM_APLICATIVO'
               AND Grupo=N'INTEGRAÇÃO' AND Valor='S')=1
        """;

    internal const string LojaSql = """
        SELECT TOP (2) CONVERT(int,u.Codigo), CONVERT(int,ISNULL(u.CodVendedor,0)), u.Usuario, CONVERT(int,e.Codigo)

        """ + UsuarioAtivo + " AND CONVERT(varbinary(max),CONVERT(nvarchar(max),u.Senha)) IN (CONVERT(varbinary(max),@senha),CONVERT(varbinary(max),@senhaOriginal))";
    internal static string? Documento(string? valor)
    {
        if(string.IsNullOrWhiteSpace(valor) || valor.Length>24) return null;
        var n=valor.Replace(".","").Replace("/","").Replace("-","").Replace(" ","");
        return n.Length==14 && n.All(char.IsAsciiDigit) ? n : null;
    }

    async Task<ServidorComercial?> Resolver(string cnpj,CancellationToken ct)
    {
        await using var db=new SqlConnection();
        await using var cmd=ComandoCentral(db,config.GetConnectionString("Connection"),cnpj);
        await db.OpenAsync(ct);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        if(r.IsDBNull(1) || r.GetInt32(2)!=1) throw new LoginIndisponivel();
        var s=new ServidorComercial(r.GetString(1),r.GetString(3),r.GetString(4),r.GetInt32(5),r.IsDBNull(6)?null:(byte[])r[6]);
        if(await r.ReadAsync(ct) || !BancoLoja.Valido(s.Ip,s.Banco,1433) || !BancoLoja.InstanciaValida(s.Instancia)) throw new LoginIndisponivel();
        return s;
    }

    public async Task<IdentidadeComercial?> Autenticar(string documento,string usuario,string senha)
    {
        var cnpj=Documento(documento);
        if(cnpj==null || string.IsNullOrWhiteSpace(usuario) || usuario.Length>150 ||
            string.IsNullOrWhiteSpace(senha) || senha.Length>256) return null;
        string etapa="Help";
        try
        {
            using var tempo=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct=tempo.Token;
            var destino=await Resolver(cnpj,ct);
            if(destino==null) return null;
            etapa="loja";
            await using var db=BancoLoja.Criar(destino.Ip,destino.Banco,1433,destino.Id,destino.Cifra,destino.Instancia);
            await using var cmd=new SqlCommand(LojaSql,db){CommandTimeout=6};
            cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=cnpj;
            cmd.Parameters.Add("@instancia",SqlDbType.NVarChar,128).Value=destino.Instancia;
            cmd.Parameters.Add("@nome",SqlDbType.NVarChar,150).Value=usuario.Trim().ToUpperInvariant();
            cmd.Parameters.Add("@senha",SqlDbType.NVarChar,256).Value=senha.ToUpperInvariant();
            // Senhas antigas com letras minúsculas só são aceitas com a grafia original.
            cmd.Parameters.Add("@senhaOriginal",SqlDbType.NVarChar,256).Value=senha;
            await db.OpenAsync(ct);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)) return null;
            var identidade=new IdentidadeComercial(r.GetInt32(0),r.GetInt32(1),r.GetString(2),cnpj,Vinculo(destino,r.GetInt32(3)));
            if(await r.ReadAsync(ct)) return null;
            return identidade;
        }
        catch(Exception ex)
        {
            log.LogWarning("Login VPN indisponível em {Etapa}. Tipo {Tipo}, SQL {Codigo}",
                etapa,ex.GetType().Name,(ex as SqlException)?.Number);
            throw new LoginIndisponivel();
        }
    }
}

