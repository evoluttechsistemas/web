using Microsoft.Data.SqlClient;
using System.Data;
using System.Net.Http.Json;

internal record PreferenciaClube(bool Aceite);
internal record CanalClube(string Cnpj,int Instancia);
internal sealed class Campanhas(Central central,IConfiguration config,ILogger<Campanhas> log) : BackgroundService
{
    // A base pode ainda estar na versão anterior do ERP.
    internal static async Task<bool> Vigencia(SqlCommand cmd,CancellationToken ct,bool vitrine=false){
        using var teste=new SqlCommand("SELECT OBJECT_ID('dbo.EvolutClubePrecoAtual','V')",cmd.Connection,cmd.Transaction);
        if(await teste.ExecuteScalarAsync(ct) is not int)return false;
        cmd.CommandText=cmd.CommandText.Replace("dbo.ProdutoPreco pp","dbo.EvolutClubePrecoAtual pp");
        if(vitrine)cmd.CommandText=cmd.CommandText.Replace("pp.PrecoClube>0","pp.Aplicativo=1 AND pp.PrecoClube>0");
        return true;
    }
    internal static async Task<IResult> Preferencia(Loja loja,Central central,Acesso acesso,bool? aceita,CancellationToken ct){
        await using var cmd=await loja.Comando(central,ct);
        await using var db=cmd.Connection!;
        if(!await Vigencia(cmd,ct))return Results.NotFound();
        var ativo=await SalvarPreferencia(cmd,acesso,aceita,ct);
        return ativo is null ? Results.Unauthorized() : Results.Ok(new {ativo=ativo.Value});
    }

    internal static async Task<bool?> SalvarPreferencia(SqlCommand cmd,Acesso acesso,bool? aceita,CancellationToken ct){
        var db=cmd.Connection!;
        cmd.Parameters.AddWithValue("@cpf",acesso.Cpf);
        cmd.Parameters.AddWithValue("@tel",acesso.Celular);
        cmd.Parameters.Add("@aceite",SqlDbType.Bit).Value=aceita.HasValue?(object)aceita.Value:DBNull.Value;
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        cmd.Transaction=tx;
        cmd.CommandText="""
            SET NOCOUNT ON;
            DECLARE @cliente int;
            SELECT @cliente=c.Codigo
            """+" "+Delivery.Membro+"""
            ;
            IF @@ROWCOUNT<>1 RETURN;
            IF @aceite IS NOT NULL
            BEGIN
                UPDATE dbo.EvolutClubeContato WITH(UPDLOCK,HOLDLOCK)
                SET Aceite=@aceite,Celular=@tel,Alterado=GETDATE() WHERE CodEmp=@emp AND CodCliente=@cliente;
                IF @@ROWCOUNT=0 INSERT dbo.EvolutClubeContato(CodEmp,CodCliente,Celular,Aceite)
                    VALUES(@emp,@cliente,@tel,@aceite);
                IF @aceite=0 UPDATE dbo.EvolutClubeContato SET Aceite=0,Alterado=GETDATE()
                    WHERE CodEmp=@emp AND Celular=@tel AND Aceite=1;
            END;
            SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.EvolutClubeAutorizado WHERE CodEmp=@emp
                AND CodCliente=@cliente AND Celular=@tel) THEN 1 ELSE 0 END;
            """;
        if(await cmd.ExecuteScalarAsync(ct) is not int ativo)return null;
        await tx.CommitAsync(ct);
        return ativo==1;
    }

    const string Reservar="""
        SET NOCOUNT ON; SET XACT_ABORT ON;
        DECLARE @agora datetime=GETDATE(),@dia date=CAST(GETDATE() AS date),@campanha int,@espera int,
                @limite int,@mensagem nvarchar(1800),@cel varchar(11),@inicio datetime,@lock int;
        EXEC @lock=sys.sp_getapplock @Resource='EvolutClubeEnvios',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=1000;
        IF @lock<0 RETURN;
        IF NOT EXISTS(SELECT 1 FROM dbo.Empresa WHERE Codigo=@emp AND @@SERVICENAME=@instancia
            AND ISNULL(Inativo,'N')='N' AND REPLACE(REPLACE(REPLACE(REPLACE(CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj)
            RETURN;
        UPDATE dbo.EvolutClubeCanal SET Conectado=@online,Verificado=@agora,LinkClube=@slug WHERE CodEmp=@emp;
        IF @@ROWCOUNT=0 INSERT dbo.EvolutClubeCanal(CodEmp,Conectado,Verificado,LinkClube) VALUES(@emp,@online,@agora,@slug);
        UPDATE dbo.EvolutClubeCampanha SET Estado='Expirada' WHERE CodEmp=@emp AND Agendada<@dia AND Estado IN ('Agendada','Enviando');
        IF @online=0 RETURN;
        SELECT TOP(1) @campanha=Codigo,@espera=Intervalo,@limite=Limite,@mensagem=Mensagem,@inicio=Criada
        FROM dbo.EvolutClubeCampanha WITH(UPDLOCK,HOLDLOCK)
        WHERE CodEmp=@emp AND LinkClube=@slug AND Agendada>=@dia AND Agendada<=@agora AND Estado IN ('Agendada','Enviando')
        ORDER BY Agendada,Codigo;
        IF @campanha IS NULL RETURN;
        IF @espera NOT BETWEEN 30 AND 3600 OR @limite NOT BETWEEN 1 AND 1000
          OR EXISTS(SELECT 1 FROM dbo.EvolutClubeEnvio WHERE Campanha=@campanha AND Estado IN ('Enviando','Incerto'))
          OR NOT EXISTS(SELECT 1 FROM dbo.EvolutClubeCampanhaItem WHERE Campanha=@campanha)
          OR EXISTS(SELECT 1 FROM dbo.EvolutClubeCampanhaItem i WHERE i.Campanha=@campanha AND NOT EXISTS(
            SELECT 1 FROM dbo.EvolutClubeOferta o JOIN dbo.Produto p ON p.Codigo=o.CodProduto
            JOIN dbo.EvolutClubePrecoAtual pp ON pp.CodProduto=p.Codigo AND pp.CodEmp=o.CodEmp
            WHERE o.CodEmp=@emp AND o.CodProduto=i.CodProduto AND p.Ativo='S' AND o.WhatsApp=1
              AND o.Versao=i.Versao AND i.Preco=pp.PrecoClube AND pp.PrecoClube<pp.PrecoVenda))
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM dbo.EvolutClubeEnvio WHERE Campanha=@campanha AND Estado='Enviando'
                AND Atualizado>DATEADD(minute,-2,@agora))
                UPDATE dbo.EvolutClubeCampanha SET Estado='Pausada' WHERE Codigo=@campanha;
            RETURN;
        END;
        IF EXISTS(SELECT 1 FROM dbo.EvolutClubeEnvio WHERE CodEmp=@emp AND Atualizado>DATEADD(second,-@espera,@agora)) RETURN;
        IF (SELECT COUNT(*) FROM dbo.EvolutClubeEnvio WHERE CodEmp=@emp AND Dia=@dia)>=@limite
        BEGIN UPDATE dbo.EvolutClubeCampanha SET Estado='Limite atingido' WHERE Codigo=@campanha; RETURN; END;
        SELECT TOP(1) @cel=a.Celular FROM dbo.EvolutClubeAutorizado a
        WHERE a.CodEmp=@emp AND a.Alterado<=@inicio AND LEN(a.Celular)=11 AND a.Celular NOT LIKE '%[^0-9]%'
        AND NOT EXISTS(SELECT 1 FROM dbo.EvolutClubeEnvio e WHERE e.CodEmp=@emp AND e.Dia=@dia AND e.Celular=a.Celular)
        ORDER BY a.CodCliente;
        IF @cel IS NULL
        BEGIN UPDATE dbo.EvolutClubeCampanha SET Estado='Concluída' WHERE Codigo=@campanha; RETURN; END;
        INSERT dbo.EvolutClubeEnvio(Campanha,CodEmp,Dia,Celular,Estado) VALUES(@campanha,@emp,@dia,@cel,'Enviando');
        UPDATE dbo.EvolutClubeCampanha SET Estado='Enviando' WHERE Codigo=@campanha;
        SELECT @campanha,@cel,@mensagem;
        """;
    private record Retorno(bool Sucesso,string? Waid,string? MessageId);
    private static readonly HttpClient cliente=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false})
        {Timeout=TimeSpan.FromSeconds(25)};
    private async Task Rodar(string slug,CanalClube canal,CancellationToken ct){
        var loja=await central.LojaHelp(slug,ct);
        if(loja==null||loja.Cnpj!=canal.Cnpj||canal.Instancia<=0)return;
        var status=await central.StatusCanal(loja,slug,canal.Instancia,ct);
        bool online=string.Equals(status,"conectado",StringComparison.OrdinalIgnoreCase);
        await using var cmd=await loja.Comando(central,ct);
        await using var db=cmd.Connection!;
        if(!await Vigencia(cmd,ct))return;
        cmd.Parameters.AddWithValue("@online",online);
        cmd.Parameters.AddWithValue("@slug",slug);
        int campanha=0;string destino="",mensagem="";
        await using(var tr=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct)){
            cmd.Transaction=tr;cmd.CommandText=Reservar;
            await using(var r=await cmd.ExecuteReaderAsync(ct)){
                if(await r.ReadAsync(ct)){
                    campanha=r.GetInt32(0);destino=r.GetString(1);mensagem=r.GetString(2);
                }
            }
            await tr.CommitAsync(ct);
        }
        if(campanha==0)return;
        cmd.Transaction=null;
        cmd.Parameters.AddWithValue("@campanha",campanha);cmd.Parameters.AddWithValue("@tel",destino);
        cmd.CommandText="""
            SELECT COUNT(*) FROM dbo.EvolutClubeAutorizado a WHERE a.CodEmp=@emp AND a.Celular=@tel
            AND EXISTS(SELECT 1 FROM dbo.EvolutClubeCampanha WHERE Codigo=@campanha AND CodEmp=@emp AND Estado='Enviando')
            """;
        string fim="Ignorado";
        if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))>0){
            fim="Incerto";
            try{
                var payload=new {contact_phone_number="55"+destino,message_body=mensagem,
                    message_custom_id="CLUBE_"+canal.Instancia+"_"+campanha+"_"+Guid.NewGuid().ToString("N"),
                    cod_instancia=canal.Instancia};
                using var resp=await cliente.PostAsJsonAsync("http://localhost:3333/enviar-mensagem",payload,ct);
                if(resp.IsSuccessStatusCode){
                    var retorno=await resp.Content.ReadFromJsonAsync<Retorno>(ct);
                    if(retorno!=null && (!string.IsNullOrWhiteSpace(retorno.Waid)
                        || !string.IsNullOrWhiteSpace(retorno.MessageId)))fim="Enviado";
                }
            }catch(Exception ex) when(!ct.IsCancellationRequested){
                log.LogWarning("Campanha {Campanha} aguardando revisão: {Erro}",campanha,ex.GetType().Name);
            }
        }
        cmd.Parameters.AddWithValue("@fim",fim);
        cmd.CommandText="""
            UPDATE dbo.EvolutClubeEnvio SET Estado=@fim,Atualizado=GETDATE()
            WHERE Campanha=@campanha AND CodEmp=@emp AND Celular=@tel AND Estado='Enviando';
            IF @fim='Incerto' UPDATE dbo.EvolutClubeCampanha SET Estado='Pausada'
                WHERE Codigo=@campanha AND CodEmp=@emp AND Estado='Enviando';
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
    protected override async Task ExecuteAsync(CancellationToken ct){
        if(!config.GetValue<bool>("Campanhas:Ativo") || config.GetValue<bool>("Demonstracao"))return;
        var canais=config.GetSection("Campanhas:Lojas").Get<Dictionary<string,CanalClube>>()??new();
        if(canais.Values.GroupBy(c=>c.Instancia).Any(g=>g.Count()>1)){
            log.LogError("Instância de WhatsApp atribuída a mais de uma loja. Campanhas desativadas.");return;
        }
        while(!ct.IsCancellationRequested){
            foreach(var par in canais){
                try{await Rodar(par.Key,par.Value,ct);}
                catch(Exception ex) when(!ct.IsCancellationRequested){
                    log.LogWarning("Falha na campanha de {Loja}: {Erro}",par.Key,ex.GetType().Name);
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(15),ct);
        }
    }
}
