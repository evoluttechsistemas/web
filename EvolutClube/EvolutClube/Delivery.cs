using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;
using System.Xml.Linq;

internal record Linha(int Codigo,decimal Quantidade,decimal Preco);
internal record Destino(string Rua,string Numero,string Bairro,string Cidade,string Complemento,string Cep,string Uf)
{
    internal bool Completo(){
        static bool Texto(string? s,int max)=>!string.IsNullOrWhiteSpace(s) && s.Length<=max;
        return Texto(Rua,50) && Texto(Numero,30) && Texto(Bairro,60) && Texto(Cidade,70)
            && Complemento is {Length:<=80} && Cep is {Length:8} && Cep.All(char.IsAsciiDigit)
            && Uf is {Length:2} && Uf.All(char.IsAsciiLetterUpper);
    }
}
internal record Compra(Guid Chave,string Pagamento,Destino? Endereco,
    decimal Taxa,decimal Total,string Observacao,Linha[] Itens,bool UsarSalvo=false,string Referencia="",bool AvisarPedido=false)
{
    internal bool Valida(){
        if(Chave==Guid.Empty
            || Pagamento is not ("PIX" or "DINHEIRO" or "CREDITO" or "DEBITO")
            || Referencia is not {Length:<=100} || Observacao is not {Length:<=200} || Itens is not {Length:>0 and <=100}
            || Itens.Any(i=>i is null || i.Codigo<=0 || i.Quantidade is <=0 or >999
                || i.Preco is <=0 or >999999 || decimal.Round(i.Quantidade,3)!=i.Quantidade
                || decimal.Round(i.Preco,2)!=i.Preco || i.Preco*i.Quantidade<0.005m)
            || Itens.DistinctBy(i=>i.Codigo).Count()!=Itens.Length || Total is <=0 or >99999999
            || Taxa is <0 or >99999) return false;
        return Endereco==null ? Taxa==0 && !UsarSalvo : Endereco.Completo();
    }
}

internal static class Delivery
{
    const string EmpresaValidada="""
        EXISTS (SELECT 1 FROM dbo.Empresa l WHERE l.Codigo=@emp AND ISNULL(l.Inativo,'N')='N'
        AND @@SERVICENAME=@instancia AND REPLACE(REPLACE(REPLACE(REPLACE(l.CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj)
        """;
    const string Clube="EXISTS(SELECT 1 "+Catalogo.Filtro+")";
    internal const string Habilitado="""
        SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Produto p JOIN dbo.ProdutoPreco pp
          ON pp.CodProduto=p.Codigo AND pp.CodEmp=@emp WHERE p.Ativo='S' AND p.EnviaForcaVendas='S')
          THEN 1 ELSE 0 END
        """+", CASE WHEN "+Clube+" THEN 1 ELSE 0 END";
    const string Produtos="""

        FROM dbo.Produto p
        JOIN dbo.ProdutoPreco pp ON pp.CodProduto=p.Codigo AND pp.CodEmp=@emp
        JOIN dbo.ProdutoEstoque e ON e.CodProduto=p.Codigo AND e.CodEmp=@emp
        LEFT JOIN dbo.Secao s ON s.Codigo=p.CodSecao
        CROSS APPLY (SELECT CONVERT(decimal(18,2),MIN(v.preco)) AS preco
            FROM (SELECT pp.PrecoVenda AS preco UNION ALL SELECT pp.PrecoClube
                UNION ALL SELECT pp.PrecoPromocao WHERE pp.DataInicioPromocao>'19000101'
                AND pp.DataInicioPromocao<=GETDATE() AND pp.DataFimPromocao>=CAST(GETDATE() AS date)) v
            WHERE v.preco>0) valor

        """;
    const string Filtro="""
         WHERE p.Ativo='S' AND p.EnviaForcaVendas='S' AND pp.PrecoVenda>0 AND valor.preco>0
         AND e.EstoqueAtual>=CASE WHEN p.PermiteDecimal='S' THEN 0.001 ELSE 1 END AND 
        """+" "+EmpresaValidada;
    internal const string Foto="SELECT p.Imagem "+Produtos+Filtro+" AND p.Codigo=@id AND DATALENGTH(p.Imagem) BETWEEN 1 AND 3145728";
    const string Taxa="""
        SELECT Valor FROM dbo.ParametroDinamico WHERE CodEmp=@emp AND Grupo='CONSUMER'
          AND Parametro='TAXA_ENTREGA_CONSUMER_DELIVERY' AND 
        """+" "+EmpresaValidada;

    static async Task<decimal?> LerTaxa(SqlCommand cmd,CancellationToken ct){
        cmd.CommandText=Taxa;
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        var texto=r[0].ToString()!.Trim();
        if(await r.ReadAsync(ct)) return null;
        if(texto.Contains(',')) texto=texto.Replace(',','.');
        return decimal.TryParse(texto,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var taxa)
            && taxa>=0 && taxa<=99999 && taxa==decimal.Round(taxa,2) ? taxa : null;
    }

    const string EnderecoCliente="""
        SELECT c.Endereco,c.NumeroEndereco,c.Bairro,c.NomeCidade,c.ComplementoEndereco,c.CEP,c.UF
        """+" "+Membro;
    static async Task<Destino?> LerEndereco(SqlCommand cmd,CancellationToken ct){
        cmd.CommandText=await Adaptar(cmd,EnderecoCliente,ct);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        string Campo(int i)=>r[i].ToString()!.Trim();
        var endereco=new Destino(Campo(0),Campo(1),Campo(2),Campo(3),Campo(4),
            new string(Campo(5).Where(char.IsAsciiDigit).ToArray()),Campo(6).ToUpperInvariant());
        return await r.ReadAsync(ct)?null:endereco;
    }
    internal static async Task<IResult> Listar(Loja loja,Central central,string? busca,int depois,bool logado,CancellationToken ct,int[]? codigos=null,Acesso? acesso=null){
        if(busca?.Length>80 || depois<0) return Results.BadRequest();
        await using var cmd=await loja.Comando(central,ct);
        await using var db=cmd.Connection!;
        Destino? endereco=null;
        if(codigos!=null){
            if(acesso==null)return Results.Unauthorized();
            cmd.Parameters.AddWithValue("@cpf",acesso.Cpf);
            cmd.Parameters.AddWithValue("@tel",acesso.Celular);
            endereco=await LerEndereco(cmd,ct);
            if(endereco==null)return Results.Unauthorized();
        }
        var taxa=await LerTaxa(cmd,ct);
        if(codigos==null){
            cmd.CommandText=Pesquisa;
            cmd.Parameters.AddWithValue("@q",busca?.Trim()??"");
            cmd.Parameters.AddWithValue("@depois",depois);
        }else{
            if(codigos.Length is <1 or >100) return Results.BadRequest();
            var nomes=codigos.Select((codigo,i)=>{
                var nome="@item"+i;
                cmd.Parameters.AddWithValue(nome,codigo);
                return nome;
            }).ToArray();
            cmd.CommandText=Selecao+" AND p.Codigo IN ("+string.Join(",",nomes)+")";
        }
        await Campanhas.Vigencia(cmd,ct);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var itens=new List<object>();
        while(itens.Count<(codigos==null?40:100) && await r.ReadAsync(ct))
            itens.Add(new {codigo=r[0],nome=r[1].ToString(),unidade=r[2].ToString(),normal=r[3],preco=r[4],
                foto=r.GetInt32(5)==1,fracao=r[6].ToString()?.Trim()=="S",secao=r[7].ToString(),estoque=r[8]});
        return Results.Ok(new {logado,itens,taxa,endereco,salvo=endereco?.Completo()==true,mais=codigos==null && itens.Count==40 && await r.ReadAsync(ct)});
    }

    const string Selecao="""
        SELECT TOP (100) p.Codigo,p.Descricao,p.Unidade,pp.PrecoVenda,valor.preco,
          CASE WHEN DATALENGTH(p.Imagem) BETWEEN 1 AND 3145728 THEN 1 ELSE 0 END,
          p.PermiteDecimal,s.Descricao,
          CASE WHEN p.PermiteDecimal='S' THEN ROUND(e.EstoqueAtual,3,1) ELSE FLOOR(e.EstoqueAtual) END
        """+Produtos+Filtro;
    static readonly string Pesquisa=Selecao.Replace("TOP (100)","TOP (41)") + """

         AND p.Codigo>@depois AND (@q='' OR CHARINDEX(@q,p.Descricao)>0 OR CHARINDEX(@q,s.Descricao)>0
            OR p.EAN=@q OR CONVERT(varchar(15),p.Codigo)=@q) ORDER BY p.Codigo
        """;
    const string Consultar="""
        SELECT NumeroVenda,Situacao,Total FROM dbo.VendaIntegracaoC
        WHERE Plataforma='CLUBE' AND ID=@id AND CodEmp=@emp AND CodCliente IN (SELECT c.Codigo
        """+" "+Membro+"""
        )

        AND 
        """+" "+EmpresaValidada;
    static void Identificar(SqlCommand cmd,Guid chave){
        cmd.Parameters.Add("@id",SqlDbType.VarChar,32).Value=chave.ToString("N");
    }
    sealed record Recibo(string Numero,string Situacao,object Total,bool? AvisosAtivos=null);
    static async Task<Recibo?> LerPedido(SqlCommand cmd,CancellationToken ct){
        cmd.CommandText=Consultar.Replace(Adesao," ");
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return null;
        return new Recibo(r[0].ToString()??"",r[1].ToString()?.Trim()??"",r[2]);
    }
    const string Historico="""
        SET NOCOUNT ON;
        DECLARE @cliente int;
        SELECT @cliente=c.Codigo
        """+" "+Membro+"""
        ;
        IF @@ROWCOUNT<>1 RETURN;
        ;WITH ultimos AS (
          SELECT TOP (11) Codigo,NumeroVenda,Data,ISNULL(Situacao,'P') AS Situacao,Tipo,Entrega,Total,ID FROM dbo.VendaIntegracaoC
          WHERE Plataforma='CLUBE' AND CodEmp=@emp AND CodCliente=@cliente AND (@antes=0 OR Codigo<@antes)
          ORDER BY Codigo DESC
        )
        SELECT u.Codigo,u.NumeroVenda,u.Data,u.Situacao,u.Tipo,u.Entrega,u.Total,
               d.NomeProduto,d.Quantidade,d.Unidade,d.PrecoTotal
        FROM ultimos u LEFT JOIN dbo.VendaIntegracaoD d ON d.Plataforma='CLUBE' AND d.IDVendaIntegracaoC=u.ID
        ORDER BY u.Codigo DESC,d.Codigo
        """;
    internal static async Task<IResult> Pedidos(Loja loja,Central central,Acesso acesso,int antes,CancellationToken ct){
        await using var cmd=await loja.Comando(central,ct);
        await using var db=cmd.Connection!;
        cmd.CommandText=Historico.Replace(Adesao," ");
        cmd.Parameters.AddWithValue("@cpf",acesso.Cpf);
        cmd.Parameters.AddWithValue("@tel",acesso.Celular);
        cmd.Parameters.AddWithValue("@antes",antes);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(r.FieldCount==0) return Results.Unauthorized();
        List<object> pedidos=new(),itens=new();
        int ultimo=0;
        while(await r.ReadAsync(ct)){
            if(r.GetInt32(0)!=ultimo){
                if(pedidos.Count==10) return Results.Ok(new {pedidos,antes=ultimo});
                ultimo=r.GetInt32(0);
                itens=new();
                pedidos.Add(new {numero=r[1].ToString(),data=r.GetDateTime(2).ToString("dd/MM/yyyy HH:mm"),
                    situacao=r[3].ToString()?.Trim(),tipo=r[4].ToString()?.Trim(),taxa=r[5],total=r[6],itens});
            }
            if(!r.IsDBNull(7)) itens.Add(new {nome=r[7].ToString(),quantidade=r[8],unidade=r[9].ToString(),total=r[10]});
        }
        return Results.Ok(new {pedidos,antes=0});
    }
    const string Adesao=" JOIN dbo.EvolutClubeAdesao a ON a.CodCliente=c.Codigo AND a.CodEmp=@emp AND a.Ativo='S' ";
    internal static async Task<bool> SomenteDelivery(SqlCommand cmd,CancellationToken ct){
        cmd.CommandText=Habilitado;
        await Campanhas.Vigencia(cmd,ct);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && r.GetInt32(0)==1 && r.GetInt32(1)==0;
    }
    internal static async Task<string> Adaptar(SqlCommand cmd,string sql,CancellationToken ct){
        if(!await SomenteDelivery(cmd,ct)) return sql;
        return sql.Replace(Adesao," ").Replace("UNION ALL SELECT pp.PrecoClube",""); 
    }
    internal const string Membro="""
        FROM dbo.Cliente c
        """+Adesao+"""
        WHERE c.Inativo='N' AND c.TipoCliente='NORMAL' AND ISNULL(c.FisicaJuridica,'F')<>'J'
          AND REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),',',''),'-',''),' ','')=@cpf
          AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(c.Celular,'(',''),')',''),'-',''),' ',''),'+','') IN (@tel,'55'+@tel)
          AND
        """+" "+EmpresaValidada;
    const string Gravar="""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        DECLARE @cliente int,@agora datetime,@soma decimal(18,2),@numero int;
        SET @agora=GETDATE();
        IF EXISTS(SELECT 1 FROM dbo.VendaIntegracaoC WHERE Plataforma='CLUBE' AND ID=@id)
            BEGIN SELECT 'Chave indisponível.'; RETURN; END;
        SELECT @cliente=c.Codigo
        """+" "+Membro+"""
        ;
        IF @@ROWCOUNT<>1 BEGIN SELECT 'Confira o CPF e a ativação do clube nesta loja.'; RETURN; END;
        DECLARE @itens TABLE(cod int PRIMARY KEY,q decimal(14,3),preco decimal(18,2));
        INSERT @itens SELECT x.i.value('@c','int'),x.i.value('@q','decimal(14,3)'),x.i.value('@p','decimal(18,2)')
        FROM @xml.nodes('/itens/i') x(i);
        DECLARE @linhas TABLE(cod int PRIMARY KEY,nome nvarchar(150),unidade nvarchar(10),q decimal(14,3),
            preco decimal(18,2),total decimal(18,2));
        INSERT @linhas SELECT p.Codigo,p.Descricao,p.Unidade,i.q,valor.preco,ROUND(valor.preco*i.q,2)
        """+Produtos+" JOIN @itens i ON i.cod=p.Codigo "+Filtro+"""

          AND i.preco=valor.preco AND i.q<=e.EstoqueAtual AND (p.PermiteDecimal='S' OR FLOOR(i.q)=i.q);
        IF @@ROWCOUNT<>@n BEGIN SELECT 'Preço ou estoque mudou. Revise os itens do carrinho.'; RETURN; END;
        SELECT @soma=SUM(total) FROM @linhas;
        IF @soma IS NULL OR @soma+@taxa<>@total BEGIN SELECT 'Confira o total do pedido.'; RETURN; END;
        IF @atualizar=1
        BEGIN
            DECLARE @codCidade int;
            SELECT @codCidade=Codigo FROM dbo.Cidade
            WHERE Nome COLLATE Latin1_General_CI_AI=@cidade AND UF=@uf;
            IF @@ROWCOUNT<>1 BEGIN SELECT 'Confira a cidade e a UF. A cidade precisa estar cadastrada na loja.'; RETURN; END;
            UPDATE dbo.Cliente SET Endereco=@logradouro,NumeroEndereco=@numCasa,
                ComplementoEndereco=@complemento,Bairro=@bairro,CEP=@cep,
                CodCidade=@codCidade,NomeCidade=(SELECT Nome FROM dbo.Cidade WHERE Codigo=@codCidade),UF=@uf,
                DataHoraUltimaGravacao=@agora,UsuarioUltimaGravacao='CLUBE'
            WHERE Codigo=@cliente;
            IF @@ROWCOUNT<>1 BEGIN SELECT 'Não foi possível salvar o endereço.'; RETURN; END;
        END;
        INSERT dbo.VendaIntegracaoC
          (Plataforma,ID,Data,SubTotal,Entrega,Total,Cliente,DocumentoCliente,TelefoneCliente,CodEmp,CNPJ,Situacao,
           EnderecoEntrega,ComplementoEntrega,BairroEntrega,CidadeEntrega,CEPEntrega,EstadoEntrega,ReferenciaEntrega,
           Tipo,Preparacao,DataHoraPreparacao,Observacao,CodCliente,CodVendedor)
        SELECT 'CLUBE',@id,@agora,@soma,@taxa,@total,c.Nome,c.Cpf,@tel,@emp,@cnpj,'P',
           @rua,@complemento,@bairro,@cidade,@cep,@uf,@referencia,@tipo,'IMEDIATA',@agora,@obs,@cliente,0
        FROM dbo.Cliente c WHERE c.Codigo=@cliente;
        SET @numero=CONVERT(int,SCOPE_IDENTITY());
        UPDATE dbo.VendaIntegracaoC SET NumeroVenda=CONVERT(varchar(10),@numero) WHERE Codigo=@numero AND ID=@id;
        IF @@ROWCOUNT<>1 BEGIN SELECT 'Falha no pedido.'; RETURN; END;
        INSERT dbo.VendaIntegracaoD
          (Plataforma,IDVendaIntegracaoC,CodProduto,NomeProduto,PrecoUnitario,Quantidade,PrecoTotal,Unidade,ObservacaoItem,IDProduto)
        SELECT 'CLUBE',@id,cod,nome,preco,q,total,unidade,'',cod FROM @linhas;
        IF @@ROWCOUNT<>@n BEGIN SELECT 'Falha nos itens.'; RETURN; END;
        INSERT dbo.VendaIntegracaoPagamento(IDVendaIntegracaoC,Plataforma,TipoPagamento,Valor,Pagou,Bandeira,Indice,Troco)
        VALUES(@id,'CLUBE',@pagamento,@total,'N','',1,0);
        IF @@ROWCOUNT<>1 BEGIN SELECT 'Falha no pagamento.'; RETURN; END;
        SELECT 'OK';
        """;
    internal static async Task<bool> AvisosDisponiveis(SqlConnection db,int emp,CancellationToken ct){
        try{
            using var cmd=new SqlCommand("""
                IF OBJECT_ID('dbo.EvolutClubeAvisoPedido','U') IS NOT NULL
                AND OBJECT_ID('dbo.EvolutClubeAvisoEnvio','U') IS NOT NULL
                AND OBJECT_ID('dbo.EvolutClubeWhatsApp','U') IS NOT NULL
                SELECT 1
                """,db){CommandTimeout=3};
            if(await cmd.ExecuteScalarAsync(ct) is not int)return false;
            cmd.CommandText="""
                SELECT 1 FROM dbo.EvolutClubeWhatsApp
                WHERE CodEmp=@emp AND Acao='Ligar' AND Numero IS NOT NULL
                """;
            cmd.Parameters.AddWithValue("@emp",emp);
            return await cmd.ExecuteScalarAsync(ct) is int;
        }catch(SqlException){return false;}
    }
    // Executado após a confirmação da venda. Uma falha de aviso não desfaz o pedido.
    static async Task<bool> RegistrarAviso(SqlConnection db,int emp,Compra p,Acesso acesso){
        try{
            using var aviso=new SqlCommand("""
                SET NOCOUNT ON;
                INSERT dbo.EvolutClubeAvisoPedido(CodEmp,Pedido,IdPedido,Celular)
                SELECT v.CodEmp,v.Codigo,v.ID,v.TelefoneCliente
                FROM dbo.VendaIntegracaoC v
                JOIN dbo.EvolutClubeWhatsApp w ON w.CodEmp=v.CodEmp
                WHERE v.CodEmp=@emp AND v.ID=@id AND v.Plataforma='CLUBE' AND v.TelefoneCliente=@tel
                  AND w.Acao='Ligar' AND w.Numero IS NOT NULL;
                SELECT @@ROWCOUNT;
                """,db){CommandTimeout=3};
            Identificar(aviso,p.Chave);
            aviso.Parameters.AddWithValue("@emp",emp);
            aviso.Parameters.AddWithValue("@tel",acesso.Celular);
            return await aviso.ExecuteScalarAsync() is 1;
        }catch(Exception ex) when(ex is SqlException or InvalidOperationException or TimeoutException){
            return false;
        }
    }
    internal static async Task<IResult> Enviar(Loja loja,Central central,Compra p,Acesso acesso,CancellationToken ct){
        if(!p.Valida()) return Results.BadRequest();
        await using var cmd=await loja.Comando(central,ct);
        await using var db=cmd.Connection!;
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        cmd.Transaction=tx;
        Identificar(cmd,p.Chave);
        cmd.Parameters.AddWithValue("@cpf",acesso.Cpf);
        cmd.Parameters.AddWithValue("@tel",acesso.Celular);
        cmd.CommandText="DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@id,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=6000; SELECT @r";
        if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))<0) return Results.StatusCode(503);
        var anterior=await LerPedido(cmd,ct);
        if(anterior!=null) return Results.Ok(anterior);
        var e=p.Endereco;
        if(p.UsarSalvo && e!=await LerEndereco(cmd,ct))
            return Results.Conflict("O endereço cadastrado mudou. Confira antes de confirmar.");
        if(e!=null && await LerTaxa(cmd,ct)!=p.Taxa)
            return Results.Conflict("Taxa alterada ou indisponível. Atualize o catálogo.");
        cmd.CommandText=await Adaptar(cmd,Gravar,ct);
        await Campanhas.Vigencia(cmd,ct);
        void Arg(string nome,object valor)=>cmd.Parameters.AddWithValue("@"+nome,valor);
        Arg("total",p.Total); Arg("taxa",p.Taxa);
        Arg("pagamento",p.Pagamento); Arg("obs","Pedido feito no Delivery do Clube"+(string.IsNullOrWhiteSpace(p.Observacao)?"":"\r\n"+p.Observacao.Trim()));
        Arg("referencia",e==null?"":p.Referencia.Trim());
        Arg("tipo",e==null?"RETIRADA":"ENTREGA");
        Arg("atualizar",e!=null && !p.UsarSalvo); Arg("logradouro",e?.Rua??""); Arg("numCasa",e?.Numero??"");
        Arg("rua",e==null?"":e.Rua+", "+e.Numero); Arg("complemento",e?.Complemento??"");
        Arg("bairro",e?.Bairro??""); Arg("cidade",e?.Cidade??""); Arg("cep",e?.Cep??""); Arg("uf",e?.Uf??"");
        Arg("n",p.Itens.Length);
        cmd.Parameters.Add("@xml",SqlDbType.Xml).Value=new XElement("itens",p.Itens.Select(i=>
            new XElement("i",new XAttribute("c",i.Codigo),new XAttribute("q",i.Quantidade),
                new XAttribute("p",i.Preco)))).ToString();
        string? resultado=await cmd.ExecuteScalarAsync(ct) as string;
        if(resultado!="OK") return Results.Conflict(resultado??"Revise seu pedido.");
        var pedido=await LerPedido(cmd,ct);
        if(pedido==null) return Results.StatusCode(503);
        await tx.CommitAsync(ct);
        if(p.AvisarPedido)
            pedido=pedido with {AvisosAtivos=await RegistrarAviso(db,loja.CodEmp,p,acesso)};
        return Results.Ok(pedido);
    }
}
