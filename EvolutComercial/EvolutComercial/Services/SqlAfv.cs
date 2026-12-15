namespace EvolutComercial.Services;

internal static class SqlAfv
{
    private const string ClienteAtivo=" c.TipoCliente='NORMAL' AND c.Inativo='N' AND c.EnviaForcaVendas='S' ";
    private const string ProdutoAtivo=" p.Ativo='S' AND p.EnviaForcaVendas='S' AND pp.PrecoVenda>0 ";
    private const string Preco="""
        FROM Produto p
        INNER JOIN ProdutoPreco pp ON pp.CodProduto=p.Codigo AND pp.CodEmp=@emp
        INNER JOIN ProdutoEstoque e ON e.CodProduto=p.Codigo AND e.CodEmp=@emp
        INNER JOIN Secao s ON s.Codigo=p.CodSecao

        """;
    internal const string Clientes="""
        SELECT TOP (40) c.Codigo,c.Nome,c.Apelido,c.Endereco,c.NumeroEndereco,c.Bairro,c.NomeCidade,c.Telefone
        FROM Cliente c WHERE
        """+ClienteAtivo+"""
        AND (c.Codigo=@id OR c.Nome LIKE @busca OR c.Apelido LIKE @busca
            OR REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),'/',''),'-','')=@numero)
        ORDER BY CASE WHEN c.Codigo=@id THEN 0 ELSE 1 END,c.Nome,c.Codigo
        """;
    internal const string Produtos="""
        SELECT TOP (40) p.Codigo,p.Descricao,p.Unidade,CONVERT(decimal(18,2),pp.PrecoVenda),ISNULL(e.EstoqueAtual,0),
            ISNULL(p.PermiteDecimal,'N'),s.Descricao,CASE WHEN DATALENGTH(p.Imagem)>0 THEN 1 ELSE 0 END

        """+Preco+" WHERE "+ProdutoAtivo+"""
        AND (p.Codigo=@id OR p.EAN=@numero OR p.Descricao LIKE @busca)
        ORDER BY CASE WHEN p.EAN=@numero THEN 0 WHEN p.Codigo=@id THEN 1 ELSE 2 END,p.Descricao,p.Codigo
        """;
    internal const string Foto="SELECT p.Imagem "+Preco+" WHERE "+ProdutoAtivo+" AND p.Codigo=@id AND DATALENGTH(p.Imagem) BETWEEN 1 AND 3145728";
    internal const string Formas="""
        SELECT Codigo,Descricao,TipoPagamento,ISNULL(Parcelas,0),ISNULL(Dias,30)
        FROM FormaPagamentoAFV WHERE CodEmp=@emp AND TipoPagamento IN ('DIN','PIX','CRC','CRD','CHV','CHP')
        ORDER BY Descricao,Codigo
        """;
    internal const string Recentes="""
        SELECT TOP (15) NumeroVenda,Cliente,Total,Situacao,Data FROM VendaIntegracaoC
        WHERE CodEmp=@emp AND Plataforma='AFV' AND CodVendedor=@vendedor
          AND Observacao LIKE @origem AND Data>=DATEADD(day,-7,GETDATE())
        ORDER BY Data DESC,Codigo DESC
        """;

    // Um único lote na transação da conexão da empresa. O PDV converte NumeroVenda em int.
    internal const string Gravar="""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;
        DECLARE @lock int,@agora datetime,@soma decimal(18,2),@descricao nvarchar(200),@tipo varchar(12),
                @parcelas int,@dias int,@pagamento varchar(24),@obs nvarchar(500);
        EXEC @lock=sys.sp_getapplock @Resource=@recurso,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=6000;
        IF @lock<0 BEGIN SELECT 'OCUPADO'; RETURN; END;
        IF EXISTS(SELECT 1 FROM VendaIntegracaoC WITH(UPDLOCK,HOLDLOCK) WHERE Plataforma='AFV' AND ID=@id)
        BEGIN
            IF EXISTS(SELECT 1 FROM VendaIntegracaoC WHERE Plataforma='AFV' AND ID=@id AND CodEmp=@emp
              AND CodVendedor=@vendedor AND Observacao LIKE @assinatura+'%')
                SELECT 'REPETIDO';
            ELSE SELECT 'CONFLITO';
            RETURN;
        END;
        IF EXISTS(SELECT 1 FROM VendaIntegracaoD WHERE Plataforma='AFV' AND IDVendaIntegracaoC=@id)
           OR EXISTS(SELECT 1 FROM VendaIntegracaoPagamento WHERE Plataforma='AFV' AND IDVendaIntegracaoC=@id)
        BEGIN SELECT 'CONFLITO'; RETURN; END;
        IF NOT EXISTS(SELECT 1 FROM Usuario WITH(HOLDLOCK) WHERE Codigo=@usuario AND Inativo='N'
           AND ISNULL(CodVendedor,0)=@vendedor AND ISNULL(CodEmp,0) IN (0,@emp))
           OR ISNULL((SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM UsuarioPermissao WITH(HOLDLOCK)
              WHERE CodUsuario=@usuario AND Tipo='MODULO' AND Grupo='VENDER' AND Permissao='IntegracaoVendas'),0)<>1
        BEGIN SELECT 'ACESSO'; RETURN; END;
        SELECT @descricao=Descricao,@tipo=TipoPagamento,@parcelas=ISNULL(Parcelas,0),@dias=ISNULL(Dias,30)
        FROM FormaPagamentoAFV WITH(HOLDLOCK) WHERE Codigo=@forma AND CodEmp=@emp;
        SET @pagamento=CASE @tipo WHEN 'DIN' THEN 'DINHEIRO' WHEN 'PIX' THEN 'PIX' WHEN 'CRC' THEN 'CREDITO'
            WHEN 'CRD' THEN 'CREDIARIO' WHEN 'CHV' THEN 'CHEQUE' WHEN 'CHP' THEN 'CHEQUE PRE' END;
        IF @pagamento IS NULL OR @tipo<>@tipoEsperado OR @parcelas<>@parcelasEsperadas OR @dias<>@diasEsperados
        BEGIN SELECT 'FORMA'; RETURN; END;
        DECLARE @pedido TABLE(Cod int PRIMARY KEY,Qtd decimal(14,3),Unitario decimal(18,2));
        INSERT INTO @pedido(Cod,Qtd,Unitario)
        SELECT x.i.value('@c','int'),x.i.value('@q','decimal(14,3)'),x.i.value('@p','decimal(18,2)')
        FROM @itens.nodes('/itens/i') x(i);
        DECLARE @linhas TABLE(Cod int PRIMARY KEY,Nome nvarchar(max),Qtd decimal(14,3),Preco decimal(18,2),
                               Total decimal(18,2),Unidade nvarchar(50));
        INSERT INTO @linhas(Cod,Nome,Qtd,Preco,Total,Unidade)
        SELECT p.Codigo,p.Descricao,i.Qtd,i.Unitario,ROUND(i.Qtd*i.Unitario,2),ISNULL(p.Unidade,'')
        
        """+Preco+"""
        INNER JOIN @pedido i ON i.Cod=p.Codigo WHERE
        """+ProdutoAtivo+"""
        AND i.Unitario=CONVERT(decimal(18,2),pp.PrecoVenda) AND i.Qtd>0
        AND (p.PermiteDecimal='S' OR i.Qtd=FLOOR(i.Qtd));
        IF (SELECT COUNT(*) FROM @linhas)<>@quantos
        BEGIN SELECT 'PRODUTO'; RETURN; END;
        SELECT @soma=SUM(Total) FROM @linhas;
        IF @soma IS NULL OR @soma<=0 OR @soma<>@total BEGIN SELECT 'TOTAL'; RETURN; END;
        SET @agora=GETDATE();
        SET @obs=@assinatura+N' | '+ISNULL(@descricao,@pagamento)+N' (#'+CONVERT(nvarchar(12),@forma)+N')'
            +CASE WHEN @parcelas>1 THEN N' '+CONVERT(nvarchar(8),@parcelas)+N'x' ELSE N'' END
            +CASE WHEN @tipo='CRD' THEN N' a cada '+CONVERT(nvarchar(8),@dias)+N' dias' ELSE N'' END
            +CASE WHEN LEN(@nota)>0 THEN N' | '+@nota ELSE N'' END;
        INSERT INTO VendaIntegracaoC
            (Plataforma,ID,Data,SubTotal,Entrega,Total,Cliente,DocumentoCliente,TelefoneCliente,CodEmp,Situacao,
             EnderecoEntrega,ComplementoEntrega,BairroEntrega,CidadeEntrega,CEPEntrega,EstadoEntrega,ReferenciaEntrega,
             Tipo,NumeroVenda,Preparacao,DataHoraPreparacao,Observacao,CodCliente,CodVendedor)
        SELECT 'AFV',@id,@agora,@soma,0,@soma,c.Nome,ISNULL(c.Cpf,''),ISNULL(c.Telefone,''),@emp,'P',
            CASE WHEN @entrega=1 THEN RTRIM(ISNULL(c.Endereco,''))+
                CASE WHEN LEN(CONVERT(nvarchar(40),c.NumeroEndereco))>0 THEN ', '+CONVERT(nvarchar(40),c.NumeroEndereco) ELSE '' END ELSE '' END,
            CASE WHEN @entrega=1 THEN ISNULL(c.ComplementoEndereco,'') ELSE '' END,
            ISNULL(c.Bairro,''),ISNULL(c.NomeCidade,''),CASE WHEN @entrega=1 THEN ISNULL(c.CEP,'') ELSE '' END,
            CASE WHEN @entrega=1 THEN ISNULL(c.UF,'') ELSE '' END,'',
            CASE WHEN @entrega=1 THEN 'ENTREGA' ELSE 'RETIRADA' END,@id,'IMEDIATA',@agora,@obs,c.Codigo,@vendedor
        FROM Cliente c WHERE c.Codigo=@cliente AND
        """+ClienteAtivo+"""
        AND (@entrega=0 OR LEN(RTRIM(c.Endereco))>0)
        AND (@tipo<>'CRD' OR ISNULL(c.BloqueiaVendaCrediario,'N')<>'S');
        IF @@ROWCOUNT<>1 BEGIN SELECT 'CLIENTE'; RETURN; END;
        INSERT INTO VendaIntegracaoD
            (Plataforma,IDVendaIntegracaoC,CodProduto,NomeProduto,PrecoUnitario,Quantidade,PrecoTotal,Unidade,ObservacaoItem,IDProduto)
        SELECT 'AFV',@id,Cod,Nome,Preco,Qtd,Total,Unidade,'',Cod FROM @linhas;
        IF @@ROWCOUNT<>@quantos BEGIN SELECT 'ITENS'; RETURN; END;
        INSERT INTO VendaIntegracaoPagamento(IDVendaIntegracaoC,Plataforma,TipoPagamento,Valor,Pagou,Bandeira,Indice,Troco)
        VALUES(@id,'AFV',@pagamento,@soma,'N','',1,0);
        IF @@ROWCOUNT<>1 BEGIN SELECT 'PAGAMENTO'; RETURN; END;
        SELECT 'OK';
        """;
}
