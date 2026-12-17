using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using EvolutTech.Comercial;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;

sealed record Sessao(string Cnpj,int Empresa,string Vinculo,Guid Id,int Usuario,string Nome,DateTime Ate);
sealed class Destino {
    public int DispositivoId{get;set;}
    public string Banco{get;set;}="";
    public string Instancia{get;set;}="";
    public string Ip{get;set;}="";
    public int Porta{get;set;}
    public byte[]? SenhaProtegida{get;set;}
    public string Vinculo=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{DispositivoId}\n{Ip}\n{Banco}\n{Instancia}")));
}
sealed class Identidade {
    public int Codigo{get;set;}
    public string Usuario{get;set;}="";
    public string Razao{get;set;}="";
    public int Empresa{get;set;}
}
sealed partial class Ponto(IConfiguration config,IDataProtectionProvider provider) {
    const string Cookie="EP.Terminal";
    const string Indisponivel="Confira o CNPJ, o usuário, a senha e a liberação da empresa.";
    const string Documento="REPLACE(REPLACE(REPLACE(REPLACE(e.Cnpj,'.',''),'/',''),'-',''),' ','')";
    const string EmpresaAtiva=" ISNULL(e.Inativo,'N')='N' AND "+Documento+"=@cnpj AND @@SERVICENAME=@instancia ";
    const string Orientacao="Peça ao suporte para ativar no cadastro do usuário, em PONTO, a permissão Acesso ao painel de administração do ponto (AcessoAdministracaoPonto, grupo ADMINISTRACAO_PONTO, valor S).";
    const string ContaAtiva="""
        SELECT TOP(2) u.Codigo,u.Usuario,e.Codigo Empresa,e.Razao FROM dbo.Usuario u
        JOIN dbo.Empresa e ON ISNULL(u.CodEmp,0)=0 OR u.CodEmp=e.Codigo
        WHERE u.Inativo='N' AND u.Usuario=@nome AND
        """+" "+EmpresaAtiva;
    const string Autorizado=ContaAtiva+" AND "+"""
        (SELECT MIN(CASE WHEN p.Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao p
        WHERE p.CodUsuario=u.Codigo AND p.Tipo='PERMISSAO' AND p.Grupo='ADMINISTRACAO_PONTO'
        AND p.Permissao='AcessoAdministracaoPonto')=1
        """;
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


    static string Texto(string? v,int max,int min=0){
        string x=v?.Trim()??"";
        if(x.Length<min||x.Length>max||x.Any(char.IsControl))throw new Aviso("Revise o tamanho e o conteúdo dos campos.");
        return x;
    }
    string Proteger(Sessao s,string tipo)=>provider.CreateProtector("Ponto."+tipo).Protect(JsonSerializer.Serialize(s));
    Sessao Ler(string? valor,string tipo){
        try{
            var s=JsonSerializer.Deserialize<Sessao>(provider.CreateProtector("Ponto."+tipo).Unprotect(valor??""));
            if(s!=null&&s.Ate>DateTime.UtcNow)return s;
        }catch(Exception ex) when(ex is CryptographicException or JsonException or FormatException){}
        throw new Aviso(tipo=="admin"?"Entre novamente na administração.":"Ative o terminal neste computador.",tipo=="admin"?403:401);
    }
    async Task<Destino> Localizar(string cnpj){
        var conexao=config.GetConnectionString("Connection");
        if(string.IsNullOrWhiteSpace(conexao)) throw new Aviso("Configure ConnectionStrings__Connection no IIS do Ponto.",503);
        var b=new SqlConnectionStringBuilder(conexao){ApplicationName="EvolutPonto.Central",ConnectTimeout=6,PersistSecurityInfo=false};
        await using var central=new SqlConnection(b.ConnectionString);
        var d=await central.QuerySingleOrDefaultAsync<Destino>(CentralSql,new{cnpj},commandTimeout:8);
        if(d==null||!BancoLoja.Valido(d.Ip,d.Banco,d.Porta)||string.IsNullOrEmpty(d.Instancia)||!BancoLoja.InstanciaValida(d.Instancia))throw new Aviso(Indisponivel);
        return d;
    }
    static async Task Preparar(SqlConnection db){
        await using var tx=db.BeginTransaction();
        await Trava(db,tx,"EP:estrutura");
        using var arquivo=typeof(Ponto).Assembly.GetManifestResourceStream("EvolutPonto.Estrutura.sql")!;
        using var leitor=new StreamReader(arquivo);
        await db.ExecuteAsync(await leitor.ReadToEndAsync(),transaction:tx);
        tx.Commit();
    }
    public async Task<IResult> Executar(HttpContext ctx,string acao,Pedido p){
        var t=acao=="login"?null:Ler(ctx.Request.Cookies[Cookie],"terminal");
        if(t!=null && acao!="estado" && ctx.Request.Headers["X-Terminal"]!=t.Id.ToString())throw new Aviso("O terminal foi alterado. Reabra o ponto.",409);
        string cnpj=t?.Cnpj??new string(Texto(p.Cnpj,24).Where(char.IsAsciiDigit).ToArray());
        if(cnpj.Length!=14)throw new Aviso("Informe os 14 dígitos do CNPJ.");
        Etapa="consulta à central";
        var d=await Localizar(cnpj);
        if(t!=null&&d.Vinculo!=t.Vinculo)throw new Aviso("O banco mudou. Ative o terminal novamente.",401);
        Etapa="leitura da credencial da loja";
        await using var db=BancoLoja.Criar(d.Ip,d.Banco,d.Porta,d.DispositivoId,d.SenhaProtegida,d.Instancia);
        Etapa="conexão ao banco da loja";
        await db.OpenAsync(ctx.RequestAborted);
        await db.ExecuteAsync("SET LOCK_TIMEOUT 5000; SET XACT_ABORT ON;");
        string instancia=d.Instancia;
        if(t==null){
            Etapa="validação do usuário na loja";
            var user=await ValidarLogin(db,p,cnpj,instancia);
            var nome=Texto(p.Terminal,60,2);
            Etapa="verificação das tabelas da loja";
            var pronto=await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo') AND name IN ('EP_Terminal','EP_Historico','EP_Escala','EP_Ocorrencia')");
            if(pronto!=4){
                if(!p.Preparar)return Results.Ok(new{preparar=true,empresa=user.Razao});
                Etapa="criação das tabelas da loja";
                await Preparar(db);
            }
            t=new(cnpj,user.Empresa,d.Vinculo,Guid.NewGuid(),user.Codigo,nome,DateTime.UtcNow.AddDays(p.Lembrar?365:1));
            Etapa="proteção da sessão no servidor Web";
            var cookieTerminal=Proteger(t,"terminal");
            Etapa="registro do terminal na loja";
            await db.ExecuteAsync("INSERT dbo.EP_Terminal(Id,Empresa,Nome,Usuario) VALUES(@Id,@Empresa,@Nome,@Usuario)",t);
            ctx.Response.Cookies.Append(Cookie,cookieTerminal,new CookieOptions{
                HttpOnly=true,Secure=ctx.Request.IsHttps,SameSite=SameSiteMode.Strict,Path="/",Expires=p.Lembrar?t.Ate:null});
            return Results.Ok(new{ok=true});
        }
        Etapa="consulta ao terminal na loja";
        var loja=await db.QuerySingleOrDefaultAsync("SELECT e.Razao empresa,GETDATE() agora FROM dbo.Empresa e JOIN dbo.EP_Terminal t ON t.Empresa=e.Codigo WHERE t.Id=@Id AND t.Revogado IS NULL AND e.Codigo=@Empresa AND "+EmpresaAtiva,new{t.Id,t.Empresa,cnpj,instancia});
        if(loja==null)throw new Aviso("Terminal desativado ou empresa indisponível.",401);
        if(acao=="estado")return Results.Ok(new{empresa=(string)loja.empresa,agora=(DateTime)loja.agora,terminal=t.Nome,cnpj,id=t.Id});
        Etapa="operação no banco da loja";
        if(acao=="marcar")return Results.Ok(await Marcar(db,t,p,false));
        if(acao=="admin"){
            var u=await ValidarLogin(db,p,cnpj,instancia);
            if(u.Empresa!=t.Empresa)throw new Aviso(Indisponivel);
            if(!await PodeAdministrar(db,cnpj,instancia,u.Usuario,u.Codigo,t.Empresa))throw new Aviso(Orientacao,403);
            return Results.Ok(new{token=Proteger(t with{Usuario=u.Codigo,Nome=u.Usuario,Ate=DateTime.UtcNow.AddMinutes(20)},"admin"),nome=u.Usuario});
        }
        var a=Ler(ctx.Request.Headers["X-Admin"],"admin");
        if(a.Id!=t.Id||a.Empresa!=t.Empresa||a.Vinculo!=t.Vinculo||a.Cnpj!=cnpj||
            !await PodeAdministrar(db,cnpj,instancia,a.Nome,a.Usuario,a.Empresa))
            throw new Aviso(Orientacao,403);
        return await Administrar(db,a,p,acao,((DateTime)loja.agora).Date);
    }
    static async Task<bool> PodeAdministrar(SqlConnection db,string cnpj,string instancia,string nome,int usuario,int empresa) =>
        (await db.QueryAsync<Identidade>(Autorizado+" AND u.Codigo=@usuario AND e.Codigo=@empresa",new{cnpj,instancia,nome,usuario,empresa})).Any();
    static async Task<Identidade> ValidarLogin(SqlConnection db,Pedido p,string cnpj,string instancia){
        string nome=Texto(p.Usuario,150,1).ToUpperInvariant();
        if(string.IsNullOrWhiteSpace(p.Senha)||p.Senha.Length>256)throw new Aviso(Indisponivel);
        var lista=(await db.QueryAsync<Identidade>(ContaAtiva+"""
             AND CONVERT(varbinary(max),CONVERT(nvarchar(max),u.Senha)) IN
                 (CONVERT(varbinary(max),@senha),CONVERT(varbinary(max),@original))
            """,new{nome,cnpj,instancia,senha=p.Senha.ToUpperInvariant(),original=p.Senha})).ToList();
        if(lista.Count!=1)throw new Aviso(Indisponivel);
        return lista[0];
    }
}

