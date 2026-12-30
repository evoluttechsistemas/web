using System.Data;
using Microsoft.Data.SqlClient;

internal sealed record ServidorComercial(string Ip,string Banco,string Instancia,int Id,byte[]? Cifra,int Porta);
internal sealed class LoginIndisponivel : Exception { }
internal sealed class Central(IConfiguration config)
{
    private const string CentralSql = """
        ;WITH candidatos AS (
            SELECT r.CodCliente,ip.Ip,b.Banco,b.Instancia,d.DispositivoId,b.SenhaProtegida,b.Porta,
                CASE WHEN v.Liberado=1 AND cr.AplicadaUtc IS NOT NULL AND b.Ativo=1
                     AND b.Cnpj=@cnpj AND b.Porta BETWEEN 1 AND 65535 THEN 1 ELSE 0 END AS Disponivel,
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
        SELECT CodCliente,Ip,Disponivel,Banco,Instancia,DispositivoId,SenhaProtegida,Porta
        FROM candidatos WHERE Quantidade=1 AND Disponivel=1;
        """;

    private static void Configurar(SqlConnection db,string? conexao)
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
        opcoes.ApplicationName="EvolutClube.Central";
        db.ConnectionString=opcoes.ConnectionString;
    }

    internal async Task<string?> StatusCanal(Loja loja,string slug,int instancia,CancellationToken ct)
    {
        await using var db=new SqlConnection();
        Configurar(db,config.GetConnectionString("Connection"));
        await db.OpenAsync(ct);
        await using var cmd=new SqlCommand("""
            SELECT i.Status FROM dbo.EvolutClubeLoja l
            JOIN dbo.Cliente c ON c.CodEmp=l.CodEmp AND c.Codigo=l.CodCliente
            JOIN dbo.WhatsAppInstancia i ON i.CodEmp=l.CodEmp AND i.Codigo=@inst
            WHERE l.LinkClube=@link AND l.EmpresaLoja=@emp AND l.Ativo=1 AND ISNULL(c.Inativo,'N')<>'S'
              AND REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),'/',''),'-',''),' ','')=@cnpj
            """,db);
        cmd.Parameters.AddWithValue("@inst",instancia);
        cmd.Parameters.AddWithValue("@link",slug);
        cmd.Parameters.AddWithValue("@emp",loja.CodEmp);
        cmd.Parameters.AddWithValue("@cnpj",loja.Cnpj);
        return (await cmd.ExecuteScalarAsync(ct))?.ToString()?.Trim();
    }
    internal async Task<Loja?> LojaHelp(string slug,CancellationToken ct)
    {
        if (slug is "api" or "demo" ||
            !System.Text.RegularExpressions.Regex.IsMatch(slug,@"\A[a-z0-9][a-z0-9-]{0,59}\z")) return null;
        await using var db=new SqlConnection();
        Configurar(db,config.GetConnectionString("Connection"));
        await using var cmd=new SqlCommand("""
            SELECT TOP (2) COALESCE(NULLIF(LTRIM(RTRIM(c.Apelido)),''),c.Nome),
                REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),'/',''),'-',''),' ',''),
                l.EmpresaLoja
            FROM dbo.EvolutClubeLoja l
            JOIN dbo.Cliente c ON c.CodEmp=l.CodEmp AND c.Codigo=l.CodCliente
            WHERE l.LinkClube=@link AND l.Ativo=1 AND ISNULL(c.Inativo,'N')<>'S'
            """,db){CommandTimeout=5};
        cmd.Parameters.Add("@link",SqlDbType.VarChar,60).Value=slug;
        await db.OpenAsync(ct);
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var loja=new Loja(rd[0].ToString()!.Trim(),rd[1].ToString()!,rd.GetInt32(2));
        if (loja.Nome.Length==0 || loja.Cnpj.Length!=14 || !loja.Cnpj.All(char.IsAsciiDigit) ||
            await rd.ReadAsync(ct)) return null;
        return loja;
    }

    internal static SqlCommand ComandoCentral(SqlConnection db,string? conexao,string cnpj)
    {
        Configurar(db,conexao);
        bool viaHelp=!string.IsNullOrWhiteSpace(conexao);
        var cmd=new SqlCommand(viaHelp ? CentralSql : "dbo.EvolutComercial_ResolverServidorVPN",db)
        {
            CommandType=viaHelp ? CommandType.Text : CommandType.StoredProcedure,CommandTimeout=5
        };
        cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=cnpj;
        return cmd;
    }
    internal async Task<(SqlConnection,string)> Conectar(string cnpj,CancellationToken ct)
    {
        var s=await Resolver(cnpj,ct) ?? throw new LoginIndisponivel();
        var usuario=config[$"AcessoLoja:{cnpj}:Usuario"];
        var senha=config[$"AcessoLoja:{cnpj}:Senha"];
        if (usuario!=null || senha!=null)
        {
            if (string.IsNullOrWhiteSpace(usuario) || string.IsNullOrEmpty(senha))
                throw new InvalidOperationException("Acesso da loja incompleto.");
        }
        return (BancoLoja.Criar(s.Ip,s.Banco,s.Porta,s.Id,s.Cifra,s.Instancia,usuario,senha),s.Instancia);
    }

    private async Task<ServidorComercial?> Resolver(string cnpj,CancellationToken ct)
    {
        await using var db=new SqlConnection();
        await using var cmd=ComandoCentral(db,config.GetConnectionString("Connection"),cnpj);
        await db.OpenAsync(ct);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        if(r.IsDBNull(1) || r.GetInt32(2)!=1) throw new LoginIndisponivel();
        var s=new ServidorComercial(r.GetString(1),r.GetString(3),r.GetString(4),r.GetInt32(5),r.IsDBNull(6)?null:(byte[])r[6],r.FieldCount>7?r.GetInt32(7):1433);
        if(await r.ReadAsync(ct) || !BancoLoja.Valido(s.Ip,s.Banco,s.Porta) || !BancoLoja.InstanciaValida(s.Instancia)) throw new LoginIndisponivel();
        return s;
    }

}
