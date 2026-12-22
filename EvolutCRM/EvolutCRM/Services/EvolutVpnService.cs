using Dapper;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

public sealed partial class EvolutVpnService(IConfiguration cfg, UserState estado, AdminService admin)
{
    /// <summary>Nome = razão social; Fantasia = nome fantasia (Cliente.Apelido).</summary>
    public sealed record Cliente(int Codigo, string Nome, string Fantasia);
    public sealed record Equipamento(int Id, int Codigo, string Empresa, string Nome,
        string Tipo, string Ip, bool Bloqueio, bool Registrado, DateTime? Contato, string Usuario, string Acao, DateTime Data, long Versao,
        DateTime? Handshake, bool Aplicado)
    {
        public string EstadoVpn(DateTime agora)
        {
            if (Bloqueio) return "Bloqueio solicitado";
            if (!Registrado) return "Aguardando instalação";
            if (!Aplicado) return "Túnel não aplicado";
            if (!Handshake.HasValue) return "Sem confirmação";
            var idade=(agora-Handshake.Value).TotalSeconds;
            if (idade<0) return "Conferir relógio";
            return idade<=180 ? "Conectado" : "Sem sinal recente";
        }
    }
    public sealed record Acesso(int Origem, int Destino, int PortaTcp);
    /// <summary>Fantasias: código do cliente → nome fantasia (para buscar e mostrar na lista).</summary>
    public sealed record Painel(bool Editar, List<Equipamento> Itens, List<Acesso> Acessos,bool Query,Dictionary<int,string>? Fantasias=null);
    public sealed class Aviso(string mensagem) : Exception(mensagem);

    private SqlConnection Abrir() => new(cfg.GetConnectionString("Connection"));

    private async Task<(int Emp, string Usuario, bool Editar)> Validar(int empresa, bool escrita)
    {
        var usuario = estado.CurrentUser;
        if (!estado.IsReady || empresa <= 0 || empresa != estado.CurrentCompanyId ||
            string.IsNullOrWhiteSpace(usuario) ||
            !await admin.UsuarioTemPermissaoAsync(usuario, "ADMIN_ACESSAR") ||
            !await admin.UsuarioTemPermissaoAsync(usuario, "ADMIN_VPN_VER"))
            throw new UnauthorizedAccessException();
        var editar = await admin.UsuarioTemPermissaoAsync(usuario, "ADMIN_VPN_GERIR");
        if ((escrita && !editar) || empresa != estado.CurrentCompanyId || usuario != estado.CurrentUser)
            throw new UnauthorizedAccessException();
        return (empresa, usuario, editar);
    }

    public async Task<Painel> Listar(int empresa)
    {
        var ctx = await Validar(empresa, false);
        await using var db = Abrir();
        var itens = await db.QueryAsync<Equipamento>("""
            SELECT d.DispositivoId Id, r.CodCliente Codigo, ISNULL(c.Nome,N'Cadastro indisponível') Empresa,
                   d.Nome,d.Tipo,e.Ip,d.BloqueioSolicitado Bloqueio,CONVERT(bit,CASE WHEN d.ChavePublica IS NULL THEN 0 ELSE 1 END) Registrado,x.ContatoUtc Contato,
                   a.Usuario,a.Acao,a.DataUtc Data,ISNULL(a.LogId,CONVERT(bigint,0)) Versao,x.HandshakeUtc Handshake,
                   CONVERT(bit,CASE WHEN x.BloqueioAplicado=0 THEN 1 ELSE 0 END) Aplicado
            FROM dbo.EvolutVPN_Rede r
            JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId
            JOIN dbo.EvolutVPN_EnderecoIP e ON e.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente
            LEFT JOIN dbo.EvolutVPN_Conexao x ON x.DispositivoId=d.DispositivoId
            OUTER APPLY (SELECT TOP 1 LogId,Usuario,Acao,DataUtc FROM dbo.EvolutVPN_Log
                         WHERE DispositivoId=d.DispositivoId ORDER BY LogId DESC) a
            WHERE r.CodEmp=@Emp ORDER BY c.Nome,r.CodCliente,d.Nome
            """, new { ctx.Emp });
        var acessos = await db.QueryAsync<Acesso>("""
            SELECT a.Origem,a.Destino,a.PortaTcp FROM dbo.EvolutVPN_Autorizacao a
            JOIN dbo.EvolutVPN_Rede r ON a.RedeId=r.RedeId WHERE a.Ativa=1 AND r.CodEmp=@Emp
            """,new {ctx.Emp});
        var fantasias = (await db.QueryAsync<(int Codigo, string Fantasia)>("""
            SELECT DISTINCT CONVERT(int,r.CodCliente) Codigo,ISNULL(c.Apelido,N'') Fantasia FROM dbo.EvolutVPN_Rede r
            JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente WHERE r.CodEmp=@Emp
            """, new { ctx.Emp })).GroupBy(x => x.Codigo).ToDictionary(g => g.Key, g => g.First().Fantasia.Trim());
        return new(ctx.Editar, itens.ToList(), acessos.ToList(),await admin.UsuarioTemPermissaoAsync(ctx.Usuario,"ADMIN_QUERY_CONSULTAR"),fantasias);
    }

    public async Task<List<Cliente>> Buscar(int empresa, string termo)
    {
        var ctx = await Validar(empresa, true);
        termo = termo.Trim();
        if (termo.Length is < 1 or > 80) throw new Aviso("Informe o nome fantasia, a razão social ou o código do cliente.");
        await using var db = Abrir();
        // Busca pela razão social (Nome), pelo nome fantasia (Apelido) ou pelo código.
        // Primeiro o código exato, depois quem começa com o que foi digitado, depois quem só contém.
        return (await db.QueryAsync<Cliente>("""
            SELECT TOP 30 CONVERT(int,Codigo) Codigo,ISNULL(Nome,'') Nome,ISNULL(Apelido,'') Fantasia FROM dbo.Cliente
            WHERE CodEmp=@Emp AND ISNULL(Inativo,'N')<>'S'
            AND (CHARINDEX(@termo,Nome)>0 OR CHARINDEX(@termo,ISNULL(Apelido,''))>0 OR CONVERT(varchar(20),Codigo)=@termo)
            ORDER BY CASE WHEN CONVERT(varchar(20),Codigo)=@termo THEN 0
                          WHEN ISNULL(Apelido,'') LIKE @termo+'%' OR Nome LIKE @termo+'%' THEN 1 ELSE 2 END,
                     ISNULL(NULLIF(Apelido,''),Nome),Codigo
            """, new { ctx.Emp, termo })).ToList();
    }

    public async Task Cadastrar(int empresa, int codigo, string nome, string tipo)
    {
        var ctx = await Validar(empresa, true);
        nome = nome.Trim();
        if (codigo <= 0 || nome.Length is < 1 or > 80 || nome.Any(char.IsControl) ||
            tipo is not ("Estacao" or "Servidor")) throw new Aviso("Confira o cliente, o tipo e o nome.");
        await using var db = Abrir();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var p = new { ctx.Emp, ctx.Usuario, codigo, nome, tipo };
        var n = await db.QuerySingleAsync<int>("""
            SELECT Proximo FROM dbo.EvolutVPN_Configuracao WITH(UPDLOCK,HOLDLOCK) WHERE Id=1 AND Versao=1
            """, transaction:tx);
        if (n >= 64770) throw new Aviso("Faixa de endereços esgotada.");
        string ip = Endereco(n);
        var id = await db.QuerySingleOrDefaultAsync<int>("""
            IF NOT EXISTS(SELECT 1 FROM dbo.Cliente WITH(HOLDLOCK)
               WHERE Codigo=@codigo AND CodEmp=@Emp AND ISNULL(Inativo,'N')<>'S') RETURN;
            DECLARE @rede int;
            SELECT @rede=RedeId FROM dbo.EvolutVPN_Rede WHERE CodEmp=@Emp AND CodCliente=@codigo;
            IF @rede IS NULL
            BEGIN
                INSERT dbo.EvolutVPN_Rede(CodEmp,CodCliente) VALUES(@Emp,@codigo);
                SET @rede=SCOPE_IDENTITY();
            END;
            -- Servidor removido (sem IP) não conta: a loja pode cadastrar outro
            IF @tipo='Servidor' AND EXISTS(SELECT 1 FROM dbo.EvolutVPN_Dispositivo s WITH(UPDLOCK,HOLDLOCK)
                WHERE s.RedeId=@rede AND s.Tipo='Servidor' AND EXISTS(SELECT 1 FROM dbo.EvolutVPN_EnderecoIP ipx WHERE ipx.DispositivoId=s.DispositivoId))
            BEGIN
                SELECT -1;
                RETURN;
            END;
            INSERT dbo.EvolutVPN_Dispositivo(RedeId,Nome,Tipo) VALUES(@rede,@nome,@tipo);
            SELECT CONVERT(int,SCOPE_IDENTITY());
            """, p, tx);
        if (id == -1) throw new Aviso("O cliente já tem um servidor. Cadastre os demais computadores como estações.");
        if (id == 0) throw new Aviso("Cliente inativo ou indisponível nesta empresa.");
        await db.ExecuteAsync("""
            INSERT dbo.EvolutVPN_EnderecoIP(DispositivoId,Ip) VALUES(@id,@ip);
            UPDATE dbo.EvolutVPN_Configuracao SET Proximo=Proximo+1 WHERE Id=1;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao) VALUES(@id,@Usuario,N'Cadastro');
            """, new { id, ip, ctx.Usuario }, tx);
        await tx.CommitAsync();
    }

    internal static string Endereco(int n) => $"10.100.{1+n/254}.{1+n%254}";

    public async Task<string> EmitirCodigo(int empresa, int id, long? versaoAnterior = null)
    {
        var ctx = await Validar(empresa, true);
        var segredo = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var hash = System.Security.Cryptography.SHA256.HashData(segredo);
        await using var db = Abrir();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var ok = await db.QuerySingleOrDefaultAsync<int>("""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            SET ARITHABORT ON;
            IF NOT EXISTS(SELECT 1 FROM dbo.EvolutVPN_Dispositivo d WITH(UPDLOCK,HOLDLOCK)
                JOIN dbo.EvolutVPN_Rede r ON r.RedeId=d.RedeId
                JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente
                WHERE r.CodEmp=@Emp AND d.DispositivoId=@id AND d.BloqueioSolicitado=0
                AND ISNULL(c.Inativo,'N')<>'S'
                AND ((@versaoAnterior IS NULL AND d.ChavePublica IS NULL)
                  OR (@versaoAnterior IS NOT NULL AND d.ChavePublica IS NOT NULL AND d.Tipo='Estacao'))) RETURN;
            IF @versaoAnterior IS NOT NULL
            BEGIN
                IF @versaoAnterior<=0 OR @versaoAnterior<>ISNULL((SELECT MAX(LogId)
                    FROM dbo.EvolutVPN_Log WITH(UPDLOCK,HOLDLOCK) WHERE DispositivoId=@id),0) RETURN;
                -- A autorização pertence ao dispositivo. A chave antiga será invalidada.
                DELETE FROM dbo.EvolutVPN_Credencial WHERE DispositivoId=@id;
                UPDATE dbo.EvolutVPN_Dispositivo SET ChavePublica=NULL WHERE DispositivoId=@id;
                DELETE FROM dbo.EvolutVPN_Conexao WHERE DispositivoId=@id;
            END;
            DECLARE @rede int,@servidor int;
            SELECT @rede=RedeId FROM dbo.EvolutVPN_Dispositivo WHERE DispositivoId=@id AND Tipo='Estacao';
            IF @rede IS NOT NULL
            BEGIN
                SELECT @servidor=CASE WHEN COUNT(*)=1 THEN MAX(s.DispositivoId) END
                FROM dbo.EvolutVPN_Dispositivo s WITH(UPDLOCK,HOLDLOCK) WHERE s.RedeId=@rede AND s.Tipo='Servidor' AND EXISTS(SELECT 1 FROM dbo.EvolutVPN_EnderecoIP ipx WHERE ipx.DispositivoId=s.DispositivoId);
                IF @servidor IS NULL OR NOT EXISTS(SELECT 1 FROM dbo.EvolutVPN_Dispositivo
                    WHERE DispositivoId=@servidor AND BloqueioSolicitado=0 AND ChavePublica IS NOT NULL)
                BEGIN
                    SELECT -1;
                    RETURN;
                END;
                IF EXISTS(SELECT 1 FROM dbo.EvolutVPN_Autorizacao WITH(UPDLOCK,HOLDLOCK)
                    WHERE Origem=@id AND Ativa=1 AND (Destino<>@servidor OR PortaTcp<>1433))
                BEGIN
                    SELECT -2;
                    RETURN;
                END;
                IF NOT EXISTS(SELECT 1 FROM dbo.EvolutVPN_Autorizacao WITH(UPDLOCK,HOLDLOCK)
                    WHERE RedeId=@rede AND Origem=@id)
                BEGIN
                    INSERT dbo.EvolutVPN_Autorizacao(RedeId,Origem,Destino,PortaTcp,Ativa)
                        VALUES(@rede,@id,@servidor,1433,1);
                    INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao)
                        VALUES(@id,@Usuario,N'SQL automático para #'+CONVERT(nvarchar(12),@servidor));
                END;
            END;
            UPDATE dbo.EvolutVPN_TokenInstalacao SET RevogadoUtc=GETUTCDATE()
                WHERE DispositivoId=@id AND UsadoUtc IS NULL AND RevogadoUtc IS NULL;
            INSERT dbo.EvolutVPN_TokenInstalacao(TokenHash,DispositivoId,ExpiraUtc)
                VALUES(@hash,@id,DATEADD(minute,10,GETUTCDATE()));
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao)
                VALUES(@id,@Usuario,CASE WHEN @versaoAnterior IS NULL THEN N'Código de instalação emitido'
                    ELSE N'Reinstalação solicitada. Credencial antiga revogada' END);
            SELECT 1;
            """, new { ctx.Emp, ctx.Usuario, id, hash, versaoAnterior }, tx);
        if(ok==-1) throw new Aviso("Confira se o cliente tem exatamente um servidor registrado e sem bloqueio.");
        if(ok==-2) throw new Aviso("O acesso SQL existente diverge do servidor ou da porta esperada.");
        if(ok!=1) throw new Aviso("Cadastro indisponível, bloqueado ou alterado. Atualize a lista.");
        await tx.CommitAsync();
        return Convert.ToHexString(segredo);
    }

    public async Task AcessoSql(int empresa,int origem,int destino,bool autorizar)
    {
        var ctx=await Validar(empresa,true);
        await using var db=Abrir();
        await db.OpenAsync();
        await using var tx=await db.BeginTransactionAsync();
        var ok=await db.QuerySingleOrDefaultAsync<int>("""
            DECLARE @rede int;
            SELECT @rede=e.RedeId FROM dbo.EvolutVPN_Dispositivo e WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.EvolutVPN_Rede r ON r.RedeId=e.RedeId
            JOIN dbo.EvolutVPN_Dispositivo s WITH(UPDLOCK,HOLDLOCK) ON s.RedeId=e.RedeId
            WHERE r.CodEmp=@Emp AND e.DispositivoId=@origem AND s.DispositivoId=@destino
              AND e.Tipo='Estacao' AND s.Tipo='Servidor'
              AND (@autorizar=0 OR (e.BloqueioSolicitado=0 AND s.BloqueioSolicitado=0
                  AND e.ChavePublica IS NOT NULL AND s.ChavePublica IS NOT NULL
                  AND 1=(SELECT COUNT(*) FROM dbo.EvolutVPN_Dispositivo s2 WITH(HOLDLOCK)
                         WHERE s2.RedeId=e.RedeId AND s2.Tipo='Servidor' AND EXISTS(SELECT 1 FROM dbo.EvolutVPN_EnderecoIP ipx WHERE ipx.DispositivoId=s2.DispositivoId))
                  AND EXISTS(SELECT 1 FROM dbo.Cliente c WHERE c.CodEmp=@Emp AND c.Codigo=r.CodCliente
                      AND ISNULL(c.Inativo,'N')<>'S')));
            IF @rede IS NULL RETURN;
            IF @autorizar=1
            BEGIN
                IF EXISTS(SELECT 1 FROM dbo.EvolutVPN_Autorizacao WITH(UPDLOCK,HOLDLOCK)
                    WHERE RedeId=@rede AND Origem=@origem AND Ativa=1) RETURN;
                UPDATE dbo.EvolutVPN_Autorizacao SET Ativa=1
                    WHERE RedeId=@rede AND Origem=@origem AND Destino=@destino AND PortaTcp=1433;
                IF @@ROWCOUNT=0 INSERT dbo.EvolutVPN_Autorizacao(RedeId,Origem,Destino,PortaTcp,Ativa)
                    VALUES(@rede,@origem,@destino,1433,1);
            END
            ELSE
            BEGIN
                UPDATE dbo.EvolutVPN_Autorizacao SET Ativa=0
                    WHERE RedeId=@rede AND Origem=@origem AND Destino=@destino AND Ativa=1;
                IF @@ROWCOUNT=0 RETURN;
            END;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao)
                VALUES(@origem,@Usuario,CASE WHEN @autorizar=1 THEN N'SQL 1433 autorizado para #' ELSE N'SQL revogado para #' END
                    +CONVERT(nvarchar(12),@destino));
            SELECT 1;
            """,new {ctx.Emp,ctx.Usuario,origem,destino,autorizar},tx);
        if(ok!=1) throw new Aviso("Vínculo indisponível ou alterado. Atualize a lista.");
        await tx.CommitAsync();
    }

    public async Task RemoverEstacao(int empresa, int id, long versao, string ip)
    {
        var ctx=await Validar(empresa,true);
        await using var db=Abrir();
        await db.OpenAsync();
        await using var tx=await db.BeginTransactionAsync();
        var ok=await db.QuerySingleOrDefaultAsync<int>("""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            SET ARITHABORT ON;
            DECLARE @rede int;
            SELECT @rede=d.RedeId FROM dbo.EvolutVPN_Dispositivo d WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.EvolutVPN_Rede r ON r.RedeId=d.RedeId
            JOIN dbo.EvolutVPN_EnderecoIP e WITH(UPDLOCK,HOLDLOCK) ON e.DispositivoId=d.DispositivoId
            WHERE d.DispositivoId=@id AND r.CodEmp=@Emp AND d.Tipo='Estacao' AND e.Ip=@ip;
            IF @rede IS NULL OR @versao<=0 OR @versao<>ISNULL((SELECT MAX(LogId)
                FROM dbo.EvolutVPN_Log WITH(UPDLOCK,HOLDLOCK) WHERE DispositivoId=@id),0) RETURN;
            UPDATE dbo.EvolutVPN_TokenInstalacao SET RevogadoUtc=GETUTCDATE()
                WHERE DispositivoId=@id AND UsadoUtc IS NULL AND RevogadoUtc IS NULL;
            UPDATE dbo.EvolutVPN_Autorizacao SET Ativa=0
                WHERE RedeId=@rede AND Ativa=1 AND (Origem=@id OR Destino=@id);
            UPDATE dbo.EvolutVPN_Credencial SET RevogadaUtc=GETUTCDATE(),AplicadaUtc=NULL WHERE DispositivoId=@id;
            UPDATE dbo.EvolutVPN_Dispositivo
                SET BloqueioSolicitado=1,ChavePublica=NULL,
                    Nome=LEFT(N'[Removida '+CONVERT(nvarchar(12),@id)+N'] '+Nome,80)
                WHERE DispositivoId=@id AND RedeId=@rede AND Tipo='Estacao';
            IF @@ROWCOUNT<>1 RETURN;
            DELETE FROM dbo.EvolutVPN_EnderecoIP WHERE DispositivoId=@id AND Ip=@ip;
            IF @@ROWCOUNT<>1 RETURN;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao)
                VALUES(@id,@Usuario,N'Estação removida · '+@ip);
            SELECT 1;
            """,new {ctx.Emp,ctx.Usuario,id,versao,ip},tx);
        if(ok!=1) throw new Aviso("A estação mudou ou já foi removida. Atualize a lista.");
        await tx.CommitAsync();
    }

    /// <summary>
    /// Remove o servidor da loja (já instalado). Só é aceito quando a loja não tem mais nenhuma estação:
    /// as estações acessam o banco pelo servidor. Mesmo tratamento da estação removida: o cadastro fica
    /// no histórico (sem IP, sem chave, credencial revogada) e a central o retira do túnel na sincronização.
    /// A configuração do banco (EvolutComercial) é desativada e a senha guardada é apagada.
    /// </summary>
    public async Task RemoverServidor(int empresa, int id, long versao, string ip)
    {
        var ctx=await Validar(empresa,true);
        await using var db=Abrir();
        await db.OpenAsync();
        await using var tx=await db.BeginTransactionAsync();
        var ok=await db.QuerySingleOrDefaultAsync<int>("""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            SET ARITHABORT ON;
            DECLARE @rede int;
            SELECT @rede=d.RedeId FROM dbo.EvolutVPN_Dispositivo d WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.EvolutVPN_Rede r ON r.RedeId=d.RedeId
            JOIN dbo.EvolutVPN_EnderecoIP e WITH(UPDLOCK,HOLDLOCK) ON e.DispositivoId=d.DispositivoId
            WHERE d.DispositivoId=@id AND r.CodEmp=@Emp AND d.Tipo='Servidor' AND e.Ip=@ip;
            IF @rede IS NULL OR @versao<=0 OR @versao<>ISNULL((SELECT MAX(LogId)
                FROM dbo.EvolutVPN_Log WITH(UPDLOCK,HOLDLOCK) WHERE DispositivoId=@id),0) BEGIN SELECT 0; RETURN; END;
            -- ainda há estação (instalada ou aguardando instalação) nesta loja
            IF EXISTS(SELECT 1 FROM dbo.EvolutVPN_Dispositivo x WITH(UPDLOCK,HOLDLOCK)
                JOIN dbo.EvolutVPN_EnderecoIP xi WITH(UPDLOCK,HOLDLOCK) ON xi.DispositivoId=x.DispositivoId
                WHERE x.RedeId=@rede AND x.Tipo='Estacao') BEGIN SELECT -1; RETURN; END;
            UPDATE dbo.EvolutVPN_TokenInstalacao SET RevogadoUtc=GETUTCDATE()
                WHERE DispositivoId=@id AND UsadoUtc IS NULL AND RevogadoUtc IS NULL;
            UPDATE dbo.EvolutVPN_Autorizacao SET Ativa=0
                WHERE RedeId=@rede AND Ativa=1 AND (Origem=@id OR Destino=@id);
            UPDATE dbo.EvolutVPN_Credencial SET RevogadaUtc=GETUTCDATE(),AplicadaUtc=NULL WHERE DispositivoId=@id;
            UPDATE dbo.EvolutVPN_Comercial SET Ativo=0,SenhaProtegida=NULL WHERE DispositivoId=@id;
            UPDATE dbo.EvolutVPN_Dispositivo
                SET BloqueioSolicitado=1,ChavePublica=NULL,
                    Nome=LEFT(N'[Removido '+CONVERT(nvarchar(12),@id)+N'] '+Nome,80)
                WHERE DispositivoId=@id AND RedeId=@rede AND Tipo='Servidor';
            IF @@ROWCOUNT<>1 BEGIN SELECT 0; RETURN; END;
            DELETE FROM dbo.EvolutVPN_EnderecoIP WHERE DispositivoId=@id AND Ip=@ip;
            IF @@ROWCOUNT<>1 BEGIN SELECT 0; RETURN; END;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao)
                VALUES(@id,@Usuario,N'Servidor removido · '+@ip);
            SELECT 1;
            """,new {ctx.Emp,ctx.Usuario,id,versao,ip},tx);
        if(ok==-1) throw new Aviso("Remova antes as estações desta loja. As estações acessam o banco pelo servidor.");
        if(ok!=1) throw new Aviso("O servidor mudou ou já foi removido. Atualize a lista.");
        await tx.CommitAsync();
    }

    public async Task SolicitarBloqueio(int empresa, int id, bool bloquear)
    {
        var ctx = await Validar(empresa, true);
        await using var db = Abrir();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var p = new { ctx.Emp, ctx.Usuario, id, bloquear };
        var alterado = await db.QuerySingleAsync<int>("""
            UPDATE d SET BloqueioSolicitado=@bloquear
            FROM dbo.EvolutVPN_Dispositivo d JOIN dbo.EvolutVPN_Rede r ON r.RedeId=d.RedeId
            WHERE r.CodEmp=@Emp AND d.DispositivoId=@id AND d.BloqueioSolicitado<>@bloquear
            AND EXISTS(SELECT 1 FROM dbo.EvolutVPN_EnderecoIP ip WHERE ip.DispositivoId=d.DispositivoId)
            AND (@bloquear=1 OR EXISTS(SELECT 1 FROM dbo.Cliente c WHERE c.CodEmp=r.CodEmp
                 AND c.Codigo=r.CodCliente AND ISNULL(c.Inativo,'N')<>'S'));
            SELECT @@ROWCOUNT;
            """, p, tx);
        if (alterado != 1) throw new Aviso("Registro indisponível ou alterado. Atualize a lista.");
        await db.ExecuteAsync("""
            IF @bloquear=1 UPDATE dbo.EvolutVPN_Autorizacao SET Ativa=0 WHERE Origem=@id OR Destino=@id;
            IF @bloquear=1
                UPDATE dbo.EvolutVPN_TokenInstalacao SET RevogadoUtc=GETUTCDATE()
                WHERE DispositivoId=@id AND UsadoUtc IS NULL AND RevogadoUtc IS NULL;
            INSERT dbo.EvolutVPN_Log(DispositivoId,Usuario,Acao) VALUES(@id,@Usuario,
                CASE WHEN @bloquear=1 THEN N'Bloqueio solicitado' ELSE N'Bloqueio cancelado' END);
            """, p, tx);
        await tx.CommitAsync();
    }
}
