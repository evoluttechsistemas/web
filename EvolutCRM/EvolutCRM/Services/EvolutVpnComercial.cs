using Dapper;
using Microsoft.Data.SqlClient;
using EvolutTech.Comercial;

namespace EvolutCRM.Services;

public sealed partial class EvolutVpnService
{
    public sealed record ConfigLoja(int Rede,string Ip,string Cnpj,bool Liberado,string Banco,
        int Porta,string Instancia,bool Ativo,int Versao,bool TemSenha);

    private const string ConsultarLoja="""
        SELECT r.RedeId Rede,ip.Ip,
            REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(c.Cpf,''),'.',''),'/',''),'-',''),' ','') Cnpj,
            CONVERT(bit,CASE WHEN v.Liberado=1 AND cr.AplicadaUtc IS NOT NULL AND
                (SELECT COUNT(*) FROM dbo.EvolutVPN_Dispositivo p WHERE p.RedeId=r.RedeId AND p.Tipo='Servidor')=1
                THEN 1 ELSE 0 END) Liberado,
            ISNULL(b.Banco,N'') Banco,ISNULL(b.Porta,1433) Porta,ISNULL(b.Instancia,N'') Instancia,
            ISNULL(b.Ativo,CONVERT(bit,0)) Ativo,ISNULL(b.Versao,0) Versao,
            CONVERT(bit,CASE WHEN b.SenhaProtegida IS NULL THEN 0 ELSE 1 END) TemSenha
        FROM dbo.EvolutVPN_Rede r
        JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId AND d.Tipo='Servidor'
        JOIN dbo.EvolutVPN_EnderecoIP ip ON ip.DispositivoId=d.DispositivoId
        JOIN dbo.Cliente c ON c.Codigo=r.CodCliente AND c.CodEmp=r.CodEmp
        LEFT JOIN dbo.EvolutVPN_CentralEstado v ON v.DispositivoId=d.DispositivoId
        LEFT JOIN dbo.EvolutVPN_Credencial cr ON cr.DispositivoId=d.DispositivoId
        LEFT JOIN dbo.EvolutVPN_Comercial b ON b.DispositivoId=d.DispositivoId AND b.RedeId=d.RedeId
        WHERE r.CodEmp=@Emp AND d.DispositivoId=@id
        """;

    public async Task<ConfigLoja> LerLoja(int empresa,int id)
    {
        var ctx=await Validar(empresa,true);
        await using var db=Abrir();
        try
        {
            return await db.QuerySingleOrDefaultAsync<ConfigLoja>(ConsultarLoja,new {ctx.Emp,id})
                ?? throw new Aviso("Servidor indisponível nesta empresa.");
        }
        catch(SqlException e) when(e.Number==208)
        {throw new Aviso("Execute a configuração inicial do EvolutComercial na central.");}
    }

    public async Task<string> ConfigurarLoja(int empresa,int id,int versao,string banco,string instanciaInformada,bool ativo,bool salvar,string senha,bool padrao,int porta=1433)
    {
        var ctx=await Validar(empresa,true);
        var loja=await LerLoja(empresa,id);
        if(porta is <1 or >65535) throw new Aviso("A porta SQL deve estar entre 1 e 65535.");
        banco=banco.Trim();
        instanciaInformada=instanciaInformada.Trim();
        if(instanciaInformada.Equals("Padrão",StringComparison.OrdinalIgnoreCase)) instanciaInformada="MSSQLSERVER";
        if(loja.Versao!=versao) throw new Aviso("A configuração mudou. Reabra os detalhes.");
        byte[]? cifra=null;
        if(senha.Length>128) throw new Aviso("A senha excede o limite do SQL Server.");
        var instancia=loja.Instancia;
        if(ativo || !salvar)
        {
            if(!loja.Liberado) throw new Aviso("Confira se o único servidor da empresa foi liberado e aplicado pela central.");
            if(!BancoLoja.Valido(loja.Ip,banco,porta)) throw new Aviso("Confira o banco e o IP da VPN.");
            if(!padrao && senha.Length>0) cifra=BancoLoja.Proteger(senha,id);
            else if(!padrao && loja.TemSenha)
            {
                await using var leitura=Abrir();
                cifra=await leitura.QuerySingleOrDefaultAsync<byte[]>(
                    "SELECT SenhaProtegida FROM dbo.EvolutVPN_Comercial WHERE RedeId=@Rede AND DispositivoId=@id AND Versao=@versao",
                    new {loja.Rede,id,versao});
                if(cifra==null) throw new Aviso("Reabra os detalhes e tente novamente.");
            }
            if(!BancoLoja.InstanciaValida(instanciaInformada))
                throw new Aviso("Informe apenas o nome da instância, por exemplo SQL2019, sem IP ou porta.");
            instancia=await VerificarLoja(loja,banco,porta,id,cifra,instanciaInformada);
            if(instanciaInformada.Length>0 && !instancia.Equals(instanciaInformada,StringComparison.OrdinalIgnoreCase))
                throw new Aviso("A instância que respondeu foi "+instancia+". Confira o nome ou deixe em branco para detectar.");
            if(!salvar) return instancia;
        }
        else
        {
            if(versao==0) throw new Aviso("Ative o acesso antes de salvar a primeira configuração.");
            banco=loja.Banco; porta=loja.Porta;

        }

        await Validar(empresa,true);
        await using var db=Abrir();
        await db.OpenAsync();
        await using var tx=await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var atual=await db.QuerySingleOrDefaultAsync<ConfigLoja>(ConsultarLoja,new {ctx.Emp,id},tx);
        if(atual!=loja) throw new Aviso("O servidor mudou durante a operação. Reabra os detalhes.");
        int ok=await db.QuerySingleOrDefaultAsync<int>("""
            SET NOCOUNT ON;
            IF @versao=0
                INSERT dbo.EvolutVPN_Comercial(RedeId,DispositivoId,Cnpj,Banco,Porta,Instancia,Ativo,SenhaProtegida)
                VALUES(@Rede,@id,@Cnpj,@banco,@porta,@instancia,@ativo,@cifra);
            ELSE
            BEGIN
                UPDATE dbo.EvolutVPN_Comercial SET Banco=@banco,Porta=@porta,Instancia=@instancia,
                    SenhaProtegida=CASE WHEN @ativo=1 THEN @cifra ELSE SenhaProtegida END,
                    Cnpj=CASE WHEN @ativo=1 THEN @Cnpj ELSE Cnpj END,Ativo=@ativo,
                    Versao=Versao+1,AlteracaoUtc=GETUTCDATE()
                WHERE RedeId=@Rede AND DispositivoId=@id AND Versao=@versao;
                IF @@ROWCOUNT<>1 RETURN;
            END;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao) VALUES(@id,@Usuario,
                CASE WHEN @ativo=1 THEN N'EvolutComercial configurado, banco acessível' ELSE N'EvolutComercial desativado' END);
            SELECT 1;
            """,new {loja.Rede,id,loja.Cnpj,banco,porta,instancia,ativo,versao,ctx.Usuario,cifra},tx);
        if(ok!=1) throw new Aviso("Reabra os detalhes e tente novamente.");
        await tx.CommitAsync();
        return instancia;
    }

    private static async Task<string> VerificarLoja(ConfigLoja loja,string banco,int porta,int id,byte[]? cifra,string nome)
    {
        try
        {
            using var prazo=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await using var db=BancoLoja.Criar(loja.Ip,banco,porta,id,cifra,nome);
            await db.OpenAsync(prazo.Token);
            // A abertura com InitialCatalog já confirma o acesso ao banco informado.
            return await db.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT CONVERT(nvarchar(128),@@SERVICENAME);",
                commandTimeout:6,cancellationToken:prazo.Token));
        }
        catch(SqlException e)
        {
            throw new Aviso(e.Number switch {
                18456=>"O SQL recusou a conta configurada na central.",
                4060=>"Banco inexistente ou sem acesso. Confira o nome.",
                _ when porta!=1433 => $"Falha SQL {e.Number} em {loja.Ip}, porta TCP {porta}. Confira a porta da instância e o firewall da loja.",
                _ when nome.Length>0 && !nome.Equals("MSSQLSERVER",StringComparison.OrdinalIgnoreCase)
                    =>"Falha SQL "+e.Number+" ao acessar "+nome+". Confira a instância e o SQL Browser ou informe a porta TCP do SQL.",
                _=>"Falha SQL "+e.Number+". Confira a VPN e a instância SQL."
            });
        }
        catch(FileNotFoundException){throw new Aviso("Informe a senha SQL desta loja ou configure a senha padrão na central.");}
        catch(OperationCanceledException){throw new Aviso("Tempo de conexão esgotado.");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {throw new Aviso("Confira a configuração protegida da central e a permissão do pool do Help.");}
    }
}
