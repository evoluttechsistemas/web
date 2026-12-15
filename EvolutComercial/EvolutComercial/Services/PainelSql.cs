namespace EvolutComercial.Services;

// Todos os limites finais são exclusivos. O ano-base só altera o quadro de resultados.
internal static class PainelSql
{
    internal const string Configuracao = """
        SELECT CASE WHEN EXISTS(SELECT 1 FROM Parametros_tb WHERE TodasEmpresasPainelComercial='S') THEN 1 ELSE 0 END,
               (SELECT TOP (1) Valor FROM ParametroDinamico WHERE Grupo='PDV' AND Parametro='VALOR_ALERTA_RETIRADA_CAIXA' AND CodEmp=@emp),
               COL_LENGTH('dbo.ContaBancaria','CodEmp');
        """;

    internal static Dictionary<string,string> Consultas(bool bancoPorEmpresa) => new()
    {
        ["formas"]="""
            SELECT r.TipoPagamento, SUM(CASE WHEN v.DataMovimento>=@hoje AND v.DataMovimento<DATEADD(day,1,@hoje)
                THEN r.Valor-ISNULL(r.Troco,0) ELSE 0 END),SUM(r.Valor-ISNULL(r.Troco,0))
            FROM ContaReceber r INNER JOIN VendaC v ON v.Codigo=r.CodVendaC
            WHERE (@todas=1 OR v.CodEmp=@emp) AND v.DataMovimento>=@mes AND v.DataMovimento<@fim
            GROUP BY r.TipoPagamento ORDER BY 3 DESC;
            """,
        ["quantidade"]="""
            SELECT (SELECT COUNT(Codigo) FROM VendaC WHERE Status<>'A' AND CodOrdemServicoC IS NULL
                AND DataMovimento>=@mes AND DataMovimento<@fim AND (@todas=1 OR CodEmp=@emp))
              +(SELECT COUNT(Codigo) FROM OrdemServicoC WHERE Status='F'
                AND DataFechamento>=@mes AND DataFechamento<@fim AND (@todas=1 OR CodEmp=@emp));
            """,
        ["meta"]="""
            ;WITH meses AS (
                SELECT DATEADD(month,DATEDIFF(month,0,DataMovimento),0) AS Inicio, SUM(TotalVenda) AS Total
                FROM VendaC WHERE CodEmp=@emp AND DataMovimento>=DATEADD(month,-6,@mes) AND DataMovimento<@fim
                GROUP BY DATEADD(month,DATEDIFF(month,0,DataMovimento),0)
            )
            SELECT AVG(CASE WHEN Inicio<@mes THEN CONVERT(decimal(28,6),Total) END),
                   SUM(CASE WHEN Inicio=@mes THEN Total ELSE 0 END) FROM meses;
            """,
        ["previsao"]="""
            SELECT (SELECT SUM(Valor) FROM ContaReceber WHERE DataVencimento>=@mes AND DataVencimento<@fim AND (@todas=1 OR CodEmp=@emp)),
                   (SELECT SUM(Valor) FROM ContaPagar WHERE DataVencimento>=@mes AND DataVencimento<@fim AND (@todas=1 OR CodEmp=@emp));
            """,
        ["pagar"]="""
            SELECT Codigo,Documento,NomeFornecedor,Valor,DataVencimento FROM ContaPagar
            WHERE DataVencimento<DATEADD(day,1,@hoje) AND DataPagamento IS NULL AND (@todas=1 OR CodEmp=@emp)
            ORDER BY DataVencimento,Codigo;
            """,
        ["bancos"]="""
            SELECT Codigo,Descricao,ISNULL(SaldoConciliado,0) FROM ContaBancaria WHERE ISNULL(Inativo,'N')='N'
            """ + (bancoPorEmpresa?" AND (@todas=1 OR CodEmp=@emp)":"") + " ORDER BY Descricao;",
        ["caixas"]="""
            SELECT c.Terminal,
              SUM(CASE WHEN d.Tipo IN ('ABERTURA','VENDA','RECEBIMENTO','ACRESCIMO') THEN ISNULL(d.DIN,0)
                       WHEN d.Tipo IN ('RETIRADA','DEVOLUCAO') THEN -ISNULL(d.DIN,0) ELSE 0 END),
              c.UsuarioAbertura,c.Data
            FROM CaixaC c LEFT JOIN CaixaD d ON d.CodCaixaC=c.Codigo AND d.Terminal=c.Terminal
            WHERE c.Status='A' AND c.CodEmp=@emp
            GROUP BY c.Codigo,c.Terminal,c.UsuarioAbertura,c.Data ORDER BY c.Terminal;
            """,
        ["margens"]="""
            ;WITH produtos AS (
                SELECT d.CodProduto,d.NomeProduto,
                       SUM(ISNULL(d.PrecoTotal,0)-ISNULL(d.DescontoTotal,0)) AS Liquido,
                       SUM(ISNULL(d.PrecoCusto,0)*ISNULL(d.Quantidade,0)) AS Custo
                FROM VendaC c JOIN VendaD d ON d.CodigoVendaC=c.Codigo
                WHERE c.CodEmp=@emp AND c.DataMovimento>=@hoje AND c.DataMovimento<DATEADD(day,1,@hoje)
                GROUP BY d.CodProduto,d.NomeProduto
            )
            SELECT CodProduto,NomeProduto,(Liquido-Custo)*100.0/NULLIF(Liquido,0) AS Margem,
                   CASE WHEN Custo<=0 THEN 0 ELSE (Liquido-Custo)*100.0/NULLIF(Custo,0) END
            FROM produtos WHERE Liquido>0 ORDER BY Margem,NomeProduto;
            """,
        ["diario"]="""
            SELECT DAY(DataMovimento),
                SUM(CASE WHEN DataMovimento<@mes THEN TotalVenda ELSE 0 END)/3.0,
                SUM(CASE WHEN DataMovimento>=@mes THEN TotalVenda ELSE 0 END)
            FROM VendaC WHERE DataMovimento>=DATEADD(month,-3,@mes) AND DataMovimento<@fim
              AND (@todas=1 OR CodEmp=@emp)
            GROUP BY DAY(DataMovimento) HAVING MAX(DataMovimento)>=@mes ORDER BY 1;
            """,
        ["grafico"]="""
            SELECT DATEDIFF(month,@jan,DataMovimento)+1,SUM(TotalVenda)
            FROM VendaC WHERE Status<>'A' AND CodOrdemServicoC IS NULL
              AND DataMovimento>=DATEADD(month,-1,@jan) AND DataMovimento<DATEADD(year,1,@jan) AND (@todas=1 OR CodEmp=@emp)
            GROUP BY DATEDIFF(month,@jan,DataMovimento)
            UNION ALL
            SELECT DATEDIFF(month,@jan,DataFechamento)+1,SUM(TotalOS)
            FROM OrdemServicoC WHERE DataFechamento>=DATEADD(month,-1,@jan) AND DataFechamento<DATEADD(year,1,@jan)
              AND (@todas=1 OR CodEmp=@emp) GROUP BY DATEDIFF(month,@jan,DataFechamento);
            """,
        ["fiscal"]="""
            SELECT ModeloNota,MONTH(DataEmissao),SUM(TotalNota) FROM NotaFiscalC
            WHERE Status='ENVIADA' AND ModeloNota IN ('NFCE','NFE') AND DataEmissao>=@base AND DataEmissao<@prox
              AND (@todas=1 OR CodEmp=@emp) GROUP BY ModeloNota,MONTH(DataEmissao);
            """,
        ["sat"]="""
            SELECT 'SAT',MONTH(DataMovimento),SUM(TotalVenda) FROM VendaC
            WHERE StatusSAT='ENVIADA' AND TipoFiscal='SAT' AND DataMovimento>=@base AND DataMovimento<@prox
              AND (@todas=1 OR CodEmp=@emp) GROUP BY MONTH(DataMovimento);
            """,
        ["financeiro"]="""
            SELECT 'PAGOS',MONTH(DataPagamento),SUM(ValorPago) FROM ContaPagar WHERE DataPagamento>=@base AND DataPagamento<@prox
              AND (@todas=1 OR CodEmp=@emp) GROUP BY MONTH(DataPagamento)
            UNION ALL
            SELECT 'RECEBIDOS',MONTH(DataPagamento),SUM(ValorPago) FROM ContaReceber WHERE DataPagamento>=@base AND DataPagamento<@prox
              AND (@todas=1 OR CodEmp=@emp) GROUP BY MONTH(DataPagamento);
            """,
        ["itens"]="""
            SELECT MONTH(c.DataMovimento),SUM(d.PrecoTotal-d.DescontoTotal),SUM(d.PrecoCusto*d.Quantidade)
            FROM VendaC c INNER JOIN VendaD d ON d.CodigoVendaC=c.Codigo
            WHERE c.DataMovimento>=@base AND c.DataMovimento<@prox AND (@todas=1 OR c.CodEmp=@emp)
            GROUP BY MONTH(c.DataMovimento);
            """,
        ["servicos"]="""
            SELECT N'SERVIÇO',MONTH(c.DataMovimento),SUM(d.PrecoTotal)
            FROM OrdemServicoC c JOIN OrdemServicoS d ON d.CodOrdemServicoC=c.Codigo
            WHERE c.DataMovimento>=@base AND c.DataMovimento<@prox AND (@todas=1 OR c.CodEmp=@emp)
            GROUP BY MONTH(c.DataMovimento);
            """,
        ["compras"]="""
            SELECT 'COMPRAS',MONTH(DataEntrada),SUM(TotalEntrada) FROM EntradaC
            WHERE DataEntrada>=@base AND DataEntrada<@prox AND (@todas=1 OR CodEmp=@emp) GROUP BY MONTH(DataEntrada);
            """,
        ["avisos"]="""
            ;WITH dias AS (
                SELECT CONVERT(date,DataMovimento) AS Dia,SUM(TotalVenda) AS Valor FROM VendaC
                WHERE CodEmp=@emp AND DataMovimento IS NOT NULL GROUP BY CONVERT(date,DataMovimento)
            )
            SELECT TOP (1) Dia,Valor FROM dias ORDER BY Valor DESC,Dia DESC;
            """,
        ["comparacao"]="""
            ;WITH dias AS (
                SELECT CONVERT(date,DataMovimento) AS Dia,SUM(TotalVenda) AS Valor FROM VendaC
                WHERE CodEmp=@emp AND DataMovimento>=DATEADD(month,-1,@mes) AND DataMovimento<DATEADD(day,1,@hoje)
                GROUP BY CONVERT(date,DataMovimento)
            )
            SELECT SUM(CASE WHEN Dia>=@mes THEN Valor ELSE 0 END),
                   SUM(CASE WHEN Dia<@mes AND DAY(Dia)<=DAY(@hoje) THEN Valor ELSE 0 END),
                   (SELECT TOP (1) Dia FROM dias WHERE Dia<@mes ORDER BY Valor DESC,Dia DESC)
            FROM dias;
            """,
        ["estoque"]="SELECT SUM(EstoqueAtual) FROM ProdutoEstoque WHERE CodEmp=@emp;",
        ["recebido"]="""
            SELECT SUM(Valor),SUM(CASE WHEN DataPagamento IS NOT NULL THEN Valor ELSE 0 END)
            FROM ContaReceber WHERE CodEmp=@emp AND DataVencimento>=@mes AND DataVencimento<@fim;
            """,
        ["pago"]="""
            SELECT SUM(CASE WHEN DataVencimento>=@mes THEN Valor ELSE 0 END),
                   SUM(CASE WHEN DataVencimento<@mes THEN Valor ELSE 0 END)
            FROM ContaPagar WHERE CodEmp=@emp AND DataPagamento IS NOT NULL
              AND DataVencimento>=DATEADD(month,-1,@mes) AND DataVencimento<@fim;
            """
    };
}
