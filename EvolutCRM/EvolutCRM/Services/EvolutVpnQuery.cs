using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

public sealed partial class EvolutVpnService
{
    internal sealed record DestinoQuery(int Empresa,int Cliente,int Id,int Rede,int Versao,string Usuario,string Ip,string Banco,string Instancia,int Porta);
    internal sealed record PermissoesQuery(bool Alterar,bool Excluir);
    internal sealed record Catalogo(DestinoQuery Destino,PermissoesQuery Permissoes,int Ticket=0);
    internal sealed record Grade(string[] Colunas,List<string[]> Linhas,string Marca,bool Limitada,bool TextoAbreviado=false,bool VolumeAtingido=false);
    internal sealed record Previa(DestinoQuery Destino,string Texto,string Marca,DateTime Prazo,QueryComando.Campo[] Estrutura,bool Massa=false,long Total=1);
    internal sealed record ResultadoQuery(Grade? Dados,Previa? Revisao,QueryComando Comando,string Mensagem,long DesfazerLog=0);
    private static string ResumoQuery(string valor)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(valor)));
    // Todas as tabelas do banco da loja (dbo) são aceitas. A proteção fica nas colunas (FiltrarCampos):
    // senha, token, certificado, chave PIX, cartão etc. nunca são lidas nem alteradas.
    // Esta lista serve só para o editor já sugerir as tabelas mais usadas antes de ler a estrutura da loja.
    private static readonly HashSet<string> TabelasQuery=new(StringComparer.OrdinalIgnoreCase){
        "Cliente","Produto","ProdutoPreco","ProdutoEstoque","Secao","Grupo","SubGrupo","Marca","Unidade",
        "VendaC","VendaD","VendaPagamento","VendaIntegracaoC","VendaIntegracaoD","VendaIntegracaoPagamento",
        "FormaPagamentoAFV","ContaReceber","ContaPagar","Vendedor","OrcamentoC","OrcamentoD","PedidoC","PedidoD",
        "CompraC","CompraD","Fornecedor","Empresa","Estoque","Cidade","Bairro","Transportadora","FormaPagamento"
    };
    private const string MetadadosQuery="""
        SET LOCK_TIMEOUT 4000;
        SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 1 ELSE 0 END;
        DECLARE @obj int;
        SET @obj=OBJECT_ID(N'dbo.'+QUOTENAME(@Tabela),N'U');
        SELECT t.name Tabela,c.name Nome,ty.name Tipo,
          CONVERT(bit,CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END) Chave,
          CONVERT(bit,CASE WHEN c.is_identity=0 AND c.is_computed=0 AND c.system_type_id<>189 THEN 1 ELSE 0 END) Editavel,CONVERT(int,c.max_length) Bytes,
          CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM sys.foreign_key_columns f WHERE f.parent_object_id=c.object_id AND f.parent_column_id=c.column_id) THEN 1 ELSE 0 END) Vinculo
        FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
        JOIN sys.columns c ON c.object_id=t.object_id
        JOIN sys.types ty ON ty.user_type_id=c.user_type_id
        LEFT JOIN (SELECT i.object_id,k.column_id FROM sys.indexes i JOIN sys.index_columns k
              ON k.object_id=i.object_id AND k.index_id=i.index_id WHERE i.object_id=@obj AND i.is_primary_key=1 AND k.key_ordinal>0) pk
            ON pk.object_id=t.object_id AND pk.column_id=c.column_id
        WHERE t.object_id=@obj AND s.name='dbo' AND t.is_ms_shipped=0 ORDER BY c.column_id;
        """;
    internal static QueryComando.Campo[] FiltrarCampos(IEnumerable<QueryComando.Campo> campos){
        bool permitido(QueryComando.Campo c)=>Regex.IsMatch(c.Nome,@"^[\p{L}_][\p{L}\p{Nd}_]*\z") &&
            !Regex.IsMatch(c.Nome,"senha|password|token|segredo|chaveprivada|certificado|credencial|secret|apikey|chaveapi|conexao|chavepix|cartao|biometr|assinatura|2fa|otp",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)
            && c.Tipo.ToLowerInvariant() is "int" or "bigint" or "tinyint" or "smallint" or "bit" or "decimal" or "float" or "real"
              or "money" or "numeric" or "smallmoney" or "char" or "nchar" or "varchar" or "nvarchar" or "datetime" or "date"
              or "datetime2" or "smalldatetime" or "time" or "uniqueidentifier" or "timestamp";
        return campos.GroupBy(x=>x.Tabela,StringComparer.OrdinalIgnoreCase)
            .Where(g=>g.Select(x=>x.Tabela).Distinct().Count()==1 && g.Where(x=>x.Chave).All(permitido))
            .SelectMany(g=>g.Where(permitido)).ToArray();
    }
    private async Task<PermissoesQuery> AutorizarQuery(int emp,string usuario,QueryComando.Acao acao,int ticket,int cliente,CancellationToken ct){
        var p=await admin.GetPermissoesUsuarioAsync(usuario);
        var direitos=new PermissoesQuery(p.Contains("ADMIN_QUERY_ALTERAR"),p.Contains("ADMIN_QUERY_EXCLUIR"));
        if(!estado.IsReady||emp<=0||emp!=estado.CurrentCompanyId||usuario!=estado.CurrentUser||string.IsNullOrWhiteSpace(usuario)
           ||!p.Contains("ADMIN_ACESSAR")||!p.Contains("ADMIN_VPN_VER")||!p.Contains("ADMIN_QUERY_CONSULTAR")
           ||(acao==QueryComando.Acao.Alterar&&!direitos.Alterar)||(acao==QueryComando.Acao.Excluir&&!direitos.Excluir))
            throw new UnauthorizedAccessException();
        if(ticket!=0)await ValidarVinculoTicket(emp,usuario,ticket,cliente,p,ct);
        return direitos;
    }
    private async Task<(DestinoQuery alvo,byte[]? cifra)> ResolverQuery(int emp,int cliente,int id,string usuario,CancellationToken ct){
        await using var db=Abrir();
        var loja=await db.QuerySingleOrDefaultAsync<ConfigLoja>(new CommandDefinition(ConsultarLoja,new{emp,id},cancellationToken:ct));
        if(loja==null||!loja.Liberado||!loja.Ativo||!BancoLoja.Valido(loja.Ip,loja.Banco,loja.Porta)
           ||!BancoLoja.InstanciaValida(loja.Instancia)||string.IsNullOrWhiteSpace(loja.Instancia))
            throw new Aviso("Confira a liberação da VPN e a configuração ativa do banco no EvolutComercial.");
        var dado=await db.QuerySingleOrDefaultAsync<SenhaQuery>(new CommandDefinition("""
            SELECT b.SenhaProtegida Cifra FROM dbo.EvolutVPN_Comercial b
            JOIN dbo.EvolutVPN_Rede r ON r.RedeId=b.RedeId
            JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId AND d.DispositivoId=b.DispositivoId
            WHERE r.CodEmp=@emp AND r.CodCliente=@cliente AND r.RedeId=@Rede AND d.DispositivoId=@id
                AND d.Tipo='Servidor' AND d.BloqueioSolicitado=0 AND d.ChavePublica IS NOT NULL AND b.Ativo=1 AND b.Versao=@Versao
            """,new{emp,cliente,id,loja.Rede,loja.Versao},cancellationToken:ct));
        if(dado==null||loja.TemSenha!=(dado.Cifra!=null))throw new Aviso("Servidor bloqueado ou alterado. Reabra a Query.");
        return (new(emp,cliente,id,loja.Rede,loja.Versao,usuario,loja.Ip,loja.Banco,loja.Instancia,loja.Porta),dado.Cifra);
    }
    private sealed class SenhaQuery { public byte[]? Cifra {get;set;} }
    private static Task ConectarQuery(SqlConnection db,DestinoQuery a,CancellationToken ct) =>
        AbrirSqlLoja(db,a.Ip,a.Porta,a.Instancia,ct);

    private static async Task AbrirSqlLoja(SqlConnection db,string ip,int porta,string instancia,CancellationToken ct){
        // A abertura pode incluir a retomada do túnel. O prazo de leitura começa depois.
        var opcoes=new SqlConnectionStringBuilder(db.ConnectionString){ConnectTimeout=15};
        db.ConnectionString=opcoes.ConnectionString;
        try{
            await db.OpenAsync(ct);
        }
        catch(SqlException e) when(!ct.IsCancellationRequested){
            if(e.Number==18456)throw new Aviso("A loja respondeu, mas recusou o login SQL. Confira a credencial no Help.");
            if(e.Number==4060)throw new Aviso("O SQL Server não conseguiu abrir o banco configurado. Verifique o nome e o acesso.");
            if(e.Number is not (-2 or 53 or 258 or 10060 or 10061 or 26 or 40))throw;
            if(porta==1433 && instancia.Length>0 && !instancia.Equals("MSSQLSERVER",StringComparison.OrdinalIgnoreCase))
                throw new Aviso($"Falha ao conectar a {ip} na instância {instancia} (SQL {e.Number}). Verifique o SQL Browser, a porta da instância e a VPN.");
            // Apenas o destino SQL autorizado no Help. Não repete o login nem o comando.
            using var prazo=CancellationTokenSource.CreateLinkedTokenSource(ct);
            prazo.CancelAfter(TimeSpan.FromSeconds(3));
            using var tcp=new System.Net.Sockets.TcpClient();
            string detalhe;
            try{
                await tcp.ConnectAsync(System.Net.IPAddress.Parse(ip),porta,prazo.Token);
                detalhe="O Help alcançou a porta TCP, mas não abriu a sessão SQL. Verifique o log do SQL Server e a negociação de conexão pela VPN.";
            }
            catch(OperationCanceledException) when(!ct.IsCancellationRequested){
                detalhe="A porta não respondeu ao Help em 3 s. Confira o túnel, a porta do SQL Server e o firewall da loja.";
            }
            catch(System.Net.Sockets.SocketException falha){
                detalhe=falha.SocketErrorCode==System.Net.Sockets.SocketError.ConnectionRefused
                    ?"A conexão foi recusada. Verifique se a instância está escutando na porta indicada."
                    :$"O Help não alcançou a porta ({falha.SocketErrorCode}). Verifique a VPN e o firewall.";
            }
            throw new Aviso($"SQL {e.Number} · {ip} TCP {porta}. {detalhe} A abertura da conexão falhou.");
        }
    }
    private static async Task<QueryComando.Campo[]> EstruturaQuery(SqlConnection db,DestinoQuery alvo,string tabela,CancellationToken ct){
        using var dados=await db.QueryMultipleAsync(new CommandDefinition(MetadadosQuery,
            new{alvo.Banco,alvo.Instancia,Tabela=tabela},commandTimeout:8,cancellationToken:ct));
        if(await dados.ReadSingleAsync<int>()!=1)throw new Aviso("Banco ou instância diferente da configuração do Help.");
        return FiltrarCampos(await dados.ReadAsync<QueryComando.Campo>());
    }
    internal async Task<Catalogo> AbrirEditor(int emp,int cliente,int id,CancellationToken ct,int ticket=0){
        string usuario=estado.CurrentUser;
        var p=await AutorizarQuery(emp,usuario,QueryComando.Acao.Consultar,ticket,cliente,ct);
        var (a,_)=await ResolverQuery(emp,cliente,id,usuario,ct);
        return new(a,p,ticket);
    }
    private static SqlCommand PrepararQuery(SqlConnection db,SqlTransaction? tx,QueryComando q,string sql,int tempo=8){
        var cmd=new SqlCommand(sql,db,tx){CommandTimeout=tempo};
        for(int i=0;i<q.Valores.Count;i++)cmd.Parameters.AddWithValue("@p"+i,q.Valores[i]!);
        return cmd;
    }
    private static async Task<Grade> LerQuery(SqlConnection db,SqlTransaction? tx,QueryComando q,CancellationToken ct){
        bool consulta=q.Operacao==QueryComando.Acao.Consultar;
        using var tempo=CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool todas=consulta&&q.Todas;
        tempo.CancelAfter(TimeSpan.FromSeconds(todas?100:8));
        ct=tempo.Token;
        if(consulta)await db.ExecuteAsync(new CommandDefinition(
            // Sem o limite de custo estimado (o 5 barrava até um WHERE simples numa tabela grande sem índice).
            // A proteção da loja continua: TOP/limite de linhas, MAXDOP 1, prioridade baixa e o tempo de leitura (8 s ou 100 s).
            "SET DEADLOCK_PRIORITY LOW; SET QUERY_GOVERNOR_COST_LIMIT 0;",commandTimeout:4,cancellationToken:ct));
        using var cmd=PrepararQuery(db,tx,q,q.Leitura,todas?100:8);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var linhas=new List<string[]>();int tamanho=0;bool limitada=false,abreviado=false,volume=false;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Somar(string s){
            var bytes=Encoding.UTF8.GetBytes(s);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        foreach(var c in q.Campos)Somar(c);
        while(await r.ReadAsync(ct)){
            var valores=new string[r.FieldCount];
            for(int i=0;i<r.FieldCount;i++){
                object v=r.GetValue(i);
                string s=v switch{
                    DBNull=>"NULL",byte[] b=>Convert.ToHexString(b),DateTime d=>d.ToString("O",CultureInfo.InvariantCulture),
                    _=>Convert.ToString(v,CultureInfo.InvariantCulture)??""
                };
                Somar(v.GetType().Name);Somar(s);
                int corte=consulta?256:1024;
                if(s.Length>corte){if(char.IsHighSurrogate(s[corte-1]))corte--;
                    s=s[..corte]+"…";limitada=abreviado=true;}
                tamanho+=s.Length+16;
                valores[i]=s;
            }
            if(tamanho>(todas?40_000_000:300000)){limitada=volume=true;break;}
            linhas.Add(valores);
        }
        if(q.Operacao!=QueryComando.Acao.Consultar&&!q.Massa&&(linhas.Count!=1||limitada))
            throw new Aviso("A prévia exige exatamente um registro completo. Confira a chave e o tamanho dos campos.");
        if(consulta&&linhas.Count==q.Limite)limitada=true;
        return new(q.Campos,linhas,Convert.ToHexString(hash.GetHashAndReset()),limitada,abreviado,volume);
    }
    private static Task<long> IniciarLog(SqlConnection db,DestinoQuery a,QueryComando q,string texto,string motivo,bool gravar,CancellationToken ct,bool exportar=false) =>
        IniciarLog(db,a,q.Tabela,q.Operacao,texto,motivo,gravar,ct,exportar);
    private static async Task<long> IniciarLog(SqlConnection db,DestinoQuery a,string Tabela,QueryComando.Acao acao,string texto,string motivo,bool gravar,CancellationToken ct,bool exportar=false){
        try{
            return await db.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT dbo.EvolutVPN_QueryLog(CodEmp,CodCliente,DispositivoId,Usuario,Banco,Instancia,Ip,Operacao,Tabela,ComandoHash,Motivo,Situacao)
                VALUES(@Empresa,@Cliente,@Id,@Usuario,@Banco,@Instancia,@Ip,@op,@Tabela,@hash,@motivo,N'Iniciada');
                SELECT CONVERT(bigint,SCOPE_IDENTITY());
                """,new{a.Empresa,a.Cliente,a.Id,a.Usuario,a.Banco,a.Instancia,a.Ip,Tabela,hash=ResumoQuery(texto),motivo,
                    op=exportar?"Excel":gravar?acao.ToString():acao==QueryComando.Acao.Consultar?"Consultar":"Prévia "+acao},commandTimeout:5,cancellationToken:ct));
        }catch(SqlException ex) when(ex.Number==208){throw new Aviso("Execute o script da auditoria Query no banco do Help antes de consultar.");}
    }
    private static Task<int> FecharLog(SqlConnection db,long id,string status,int? total)=>
        db.ExecuteAsync("UPDATE dbo.EvolutVPN_QueryLog SET Situacao=@status,FimUtc=GETUTCDATE(),Linhas=@total WHERE LogId=@id",new{id,status,total},commandTimeout:5);
    internal async Task<byte[]> ExcelQuery(Catalogo catalogo,ResultadoQuery resultado,string texto,CancellationToken ct){
        var a=catalogo.Destino;
        if(resultado.Comando.Operacao!=QueryComando.Acao.Consultar||resultado.Dados==null||resultado.Revisao!=null)
            throw new Aviso("Execute uma consulta antes de exportar.");
        await AutorizarQuery(a.Empresa,a.Usuario,QueryComando.Acao.Consultar,catalogo.Ticket,a.Cliente,ct);
        if((await ResolverQuery(a.Empresa,a.Cliente,a.Id,a.Usuario,ct)).alvo!=a)
            throw new Aviso("O destino mudou. Reabra a Query.");
        await using var db=Abrir();
        long id=await IniciarLog(db,a,resultado.Comando,texto,"",false,ct,true);
        var bytes=QueryExcel.Gerar(resultado.Dados,resultado.Comando,catalogo);
        await FecharLog(db,id,"Excel gerado",resultado.Dados.Linhas.Count);
        return bytes;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int,byte> EmUso=new();
    internal async Task<ResultadoQuery> RodarQuery(Catalogo catalogo,string texto,Previa? confirmar,string motivo,CancellationToken ct,bool massa=false,bool todas=false){
        int servidor=catalogo.Destino.Id;
        if(!EmUso.TryAdd(servidor,0))throw new Aviso("Já há uma consulta neste servidor. Aguarde a conclusão.");
        try{return await ProcessarQuery(catalogo,texto,confirmar,motivo,ct,massa,todas);}
        finally{EmUso.TryRemove(servidor,out _);}
    }
    private async Task<ResultadoQuery> ProcessarQuery(Catalogo catalogo,string texto,Previa? confirmar,string motivo,CancellationToken ct,bool massa=false,bool todas=false){
        string etapa="validação no Help";
        try{
            var a=catalogo.Destino;
            var q=new QueryComando(texto,confirmar?.Massa??massa,todas&&confirmar==null);
            var tabela=q.Tabela;
            if(!Regex.IsMatch(tabela,@"^[\p{L}_][\p{L}\p{Nd}_]*\z")||tabela.Length>128)throw new Aviso("Nome de tabela inválido.");
            await AutorizarQuery(a.Empresa,a.Usuario,q.Operacao,catalogo.Ticket,a.Cliente,ct);
            bool gravar=confirmar!=null;
            motivo=gravar?motivo.Trim():"";
            if(gravar&&(confirmar!.Destino!=a||confirmar.Texto!=texto||confirmar.Prazo<DateTime.UtcNow||
                q.Operacao==QueryComando.Acao.Consultar||motivo.Length is <5 or >200))
                throw new Aviso("Confira o motivo e gere uma nova prévia.");
            var (atual,cifra)=await ResolverQuery(a.Empresa,a.Cliente,a.Id,a.Usuario,ct);
            if(a!=atual)throw new Aviso("Destino alterado. Feche e reabra a Query.");
            await using var db=BancoLoja.Criar(a.Ip,a.Banco,a.Porta,a.Id,cifra,a.Instancia);
            etapa="conexão com a loja";
            await ConectarQuery(db,a,ct);
            etapa="estrutura da tabela "+tabela;
            var campos=await EstruturaQuery(db,a,tabela,ct);
            if(confirmar!=null&&!campos.SequenceEqual(confirmar.Estrutura))throw new Aviso("A estrutura mudou. Gere outra prévia.");
            q.Preparar(campos);
            if(confirmar!=null&&confirmar.Massa!=q.Massa)throw new Aviso("Gere uma nova prévia.");
            bool emMassa=q.Massa&&q.Operacao!=QueryComando.Acao.Consultar;
            etapa="abertura da auditoria no Help";
            await using var log=Abrir();
            if(emMassa&&await log.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.EvolutVPN_QueryDesfazer',N'U') IS NULL THEN 0 ELSE 1 END",commandTimeout:5)!=1)
                throw new Aviso("Para alterar em massa, execute antes no banco do Help o script da tabela EvolutVPN_QueryDesfazer (valores antigos).");
            long id=await IniciarLog(log,a,q,texto,motivo,gravar,ct);
            bool iniciouCommit=false;
            try{
                if(!gravar&&emMassa){
                    etapa="contagem em "+q.Tabela;
                    long total;
                    using(var conta=PrepararQuery(db,null,q,q.Contagem,20))total=Convert.ToInt64(await conta.ExecuteScalarAsync(ct));
                    if(total==0)throw new Aviso("Nenhum registro atende a esse filtro. Nada seria alterado.");
                    if(total>QueryComando.LimiteMassa)
                        throw new Aviso($"O filtro atinge {total:N0} registros. O limite em massa é {QueryComando.LimiteMassa:N0} por vez: use um WHERE mais restrito.");
                    etapa="leitura de "+q.Tabela;
                    var amostra=await LerQuery(db,null,q,ct);
                    var revisao=new Previa(a,texto,amostra.Marca,DateTime.UtcNow.AddMinutes(2),campos,true,total);
                    etapa="finalização da auditoria no Help";
                    await FecharLog(log,id,"Concluída",(int)total);
                    string verbo=q.Operacao==QueryComando.Acao.Excluir?"excluir":"alterar";
                    return new(amostra,revisao,q,$"Vai {verbo} {total:N0} registro(s). Abaixo, {(total>amostra.Linhas.Count?$"{amostra.Linhas.Count} deles":"eles")} como estão hoje. Nenhuma mudança aplicada.");
                }
                if(!gravar){
                    etapa="leitura de "+q.Tabela;
                    var dados=await LerQuery(db,null,q,ct);
                    Previa? previa=q.Operacao==QueryComando.Acao.Consultar?null:new(a,texto,dados.Marca,DateTime.UtcNow.AddMinutes(2),campos);
                    etapa="finalização da auditoria no Help";
                    await FecharLog(log,id,"Concluída",dados.Linhas.Count);
                    return new(dados,previa,q,previa==null?$"{dados.Linhas.Count} registro(s) exibido(s).":"Prévia de um registro. Nenhuma mudança aplicada.");
                }
                etapa="revisão e gravação em "+q.Tabela;
                await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                if(emMassa){
                    long agora;
                    using(var conta=PrepararQuery(db,tx,q,q.Contagem,20))agora=Convert.ToInt64(await conta.ExecuteScalarAsync(ct));
                    if(agora!=confirmar!.Total)throw new Aviso($"Os registros mudaram desde a prévia ({confirmar.Total:N0} → {agora:N0}). Gere outra prévia.");
                }else{
                    var dadosAtuais=await LerQuery(db,tx,q,ct);
                    if(dadosAtuais.Marca!=confirmar!.Marca)throw new Aviso("O registro mudou. Revise os dados novamente.");
                }
                var bloqueio=await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT CASE WHEN EXISTS(SELECT 1 FROM sys.foreign_keys WHERE referenced_object_id=OBJECT_ID(@alvo)
                        AND delete_referential_action<>0 AND @excluir=1)
                        OR EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID(@alvo)
                        AND is_disabled=0 AND is_instead_of_trigger=1) THEN 1 ELSE 0 END
                    """,new{alvo="dbo."+q.Tabela,excluir=q.Operacao==QueryComando.Acao.Excluir},tx,cancellationToken:ct));
                if(bloqueio!=0)throw new Aviso("Operação com exclusão em cascata ou gatilho de substituição não permitida.");
                await AutorizarQuery(a.Empresa,a.Usuario,q.Operacao,catalogo.Ticket,a.Cliente,ct);
                if((await ResolverQuery(a.Empresa,a.Cliente,a.Id,a.Usuario,ct)).alvo!=a||confirmar.Prazo<DateTime.UtcNow)
                    throw new Aviso("Prévia expirada ou destino alterado. Confira novamente.");
                if(emMassa){
                    // Grava, lê os valores de antes (OUTPUT deleted) e guarda no Help ANTES de confirmar na loja:
                    // se o Help não gravar, a loja volta atrás (nada fica alterado sem o desfazer guardado)
                    var antes=new List<string?[]>();
                    using(var cmdMassa=PrepararQuery(db,tx,q,q.Escrita,60)){
                        await using var r=await cmdMassa.ExecuteReaderAsync(ct);
                        while(await r.ReadAsync(ct)){
                            var linha=new string?[r.FieldCount];
                            for(int i=0;i<r.FieldCount;i++)linha[i]=r.IsDBNull(i)?null:r.GetString(i);
                            antes.Add(linha);
                        }
                    }
                    if(antes.Count!=confirmar!.Total)throw new Aviso($"Quantidade afetada inesperada ({antes.Count:N0} de {confirmar.Total:N0}). Operação cancelada.");
                    etapa="gravação dos valores antigos no Help";
                    await log.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.EvolutVPN_QueryDesfazer(LogId,Tabela,Operacao,Colunas,Dados,Linhas)
                        VALUES(@id,@Tabela,@op,@colunas,@dados,@linhas);
                        """,new{id,q.Tabela,op=q.Operacao.ToString(),
                            colunas=System.Text.Json.JsonSerializer.Serialize(q.ColunasDesfazer),
                            dados=System.Text.Json.JsonSerializer.Serialize(antes),linhas=antes.Count},commandTimeout:30,cancellationToken:ct));
                    ct.ThrowIfCancellationRequested();
                    iniciouCommit=true;
                    try{await tx.CommitAsync(CancellationToken.None);}
                    catch{
                        // a loja não confirmou: o desfazer guardado não vale (não aparece para desfazer)
                        try{await log.ExecuteAsync("DELETE dbo.EvolutVPN_QueryDesfazer WHERE LogId=@id",new{id},commandTimeout:5);}catch(SqlException){}
                        throw;
                    }
                    var fim=$"Operação concluída em {antes.Count:N0} registro(s). Valores antigos guardados no log {id}.";
                    try{if(await FecharLog(log,id,"Confirmada",antes.Count)!=1)fim+=" Verifique a auditoria.";}
                    catch(Exception){fim+=" Falha ao finalizar a auditoria. Não repita a gravação.";}
                    return new(null,null,q,fim,id);
                }
                using var cmd=PrepararQuery(db,tx,q,q.Escrita);
                if(await cmd.ExecuteScalarAsync(ct) is not int n||n!=1)throw new Aviso("Quantidade afetada inesperada. Operação cancelada.");
                ct.ThrowIfCancellationRequested();
                iniciouCommit=true;
                await tx.CommitAsync(CancellationToken.None);
            }catch{
                try{await FecharLog(log,id,iniciouCommit?"Verificar confirmação":"Não concluída",null);}catch(SqlException){}
                if(iniciouCommit)throw new Aviso("Confirmação incerta. Consulte o registro antes de tentar de novo. Log "+id+".");
                throw;
            }
            var msg=$"Operação concluída em 1 registro. Log {id}.";
            try{if(await FecharLog(log,id,"Confirmada",1)!=1)msg+=" Verifique a auditoria.";}
            catch(Exception){msg+=" Falha ao finalizar a auditoria. Não repita a gravação.";}
            return new(null,null,q,msg);
        }
        catch(Exception e) when(e is SqlException or OperationCanceledException){
            e.Data["EtapaQuery"]=etapa;
            throw;
        }
    }
}
