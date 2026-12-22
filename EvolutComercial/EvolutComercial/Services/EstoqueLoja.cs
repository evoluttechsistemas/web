using System.Data;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Services;

public sealed record ProdutoEstoque(int Codigo,string Nome);
public sealed record MovimentoEstoque(string Tipo,decimal Anterior,decimal Quantidade,decimal Saldo,
    string Entrada,string Venda,string Data,string Observacao,string Usuario);
public sealed record PosicaoEstoque(int Codigo,string Produto,decimal Custo,decimal Venda,decimal Saldo,decimal Total);
public sealed class ExtratoEstoque {
    public string Produto {get;set;}="";
    public decimal Inicial,Entradas,Saidas;
    public decimal Final=>Inicial+Entradas-Saidas;
    public int Registros;
    public List<MovimentoEstoque> Linhas {get;}=[];
}
public sealed class InventarioDia {
    public int Registros;
    public decimal Custo,Venda,Saldo,Total;
    public List<PosicaoEstoque> Linhas {get;}=[];
}

internal static class EstoqueLoja {
    public const int Tamanho=60;
    static SqlCommand Comando(SqlConnection db,Acesso a,string sql,bool relatorio=false) {
        if(!(relatorio?a.RelatorioEstoque:a.ConsultaEstoque))throw new UnauthorizedAccessException();
        var cmd=new SqlCommand(sql,db){CommandTimeout=relatorio?60:25};
        cmd.Parameters.Add("@emp",SqlDbType.Int).Value=a.Empresa;
        return cmd;
    }
    static void Paginar(SqlCommand cmd,int pagina){
        if(pagina<1 || pagina>int.MaxValue/Tamanho)throw new ArgumentOutOfRangeException(nameof(pagina));
        cmd.Parameters.Add("@de",SqlDbType.Int).Value=(pagina-1)*Tamanho+1;
        cmd.Parameters.Add("@ate",SqlDbType.Int).Value=pagina*Tamanho;
    }
    public static async Task<List<ProdutoEstoque>> Buscar(SqlConnection db,Acesso a,string termo,CancellationToken ct){
        using var cmd=Comando(db,a,"""
            SELECT TOP (31) p.Codigo,p.Descricao FROM dbo.Produto p
            WHERE p.Ativo='S' AND EXISTS(SELECT 1 FROM dbo.ProdutoPreco pp WHERE pp.CodEmp=@emp AND pp.CodProduto=p.Codigo)
              AND (p.Codigo=@codigo OR p.Descricao LIKE @texto)
            ORDER BY CASE WHEN p.Codigo=@codigo THEN 0 ELSE 1 END,p.Descricao,p.Codigo
            """);
        cmd.Parameters.Add("@codigo",SqlDbType.Int).Value=int.TryParse(termo,out int codigo)?codigo:DBNull.Value;
        cmd.Parameters.Add("@texto",SqlDbType.NVarChar,500).Value="%"+termo.Replace("[","[[]").Replace("%","[%]").Replace("_","[_]")+"%";
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var lista=new List<ProdutoEstoque>();
        while(await r.ReadAsync(ct)) lista.Add(new(Convert.ToInt32(r[0]),Texto(r,1)));
        return lista;
    }
    static string Texto(SqlDataReader r,int i)=>r[i].ToString()?.Trim()??"";
    static decimal Numero(SqlDataReader r,int i)=>r.IsDBNull(i)?0:Convert.ToDecimal(r[i]);

    // ROW_NUMBER e somas por intervalo também atendem ao SQL Server 2008.
    public static async Task<ExtratoEstoque?> Consultar(SqlConnection db,Acesso a,int codigo,DateTime inicio,DateTime fim,int pagina,CancellationToken ct){
        using var cmd=Comando(db,a,"""
            SET NOCOUNT ON;
            SELECT p.Descricao FROM dbo.Produto p
            WHERE p.Ativo='S' AND p.Codigo=@codigo AND EXISTS
              (SELECT 1 FROM dbo.ProdutoPreco pp WHERE pp.CodProduto=p.Codigo AND pp.CodEmp=@emp);
            IF @@ROWCOUNT=0 RETURN;
            SELECT SUM(CASE TipoMovimento WHEN 'E' THEN Quantidade WHEN 'S' THEN -Quantidade ELSE 0 END)
            FROM dbo.Estoque WHERE CodProduto=@codigo AND CodEmp=@emp AND Data<@inicio;
            SELECT ROW_NUMBER() OVER(ORDER BY DataHora,Data,TipoMovimento,Entrada,Venda,Quantidade) AS Pos,
                TipoMovimento,Quantidade,Entrada,Venda,DataHora,Observacao,Usuario
            INTO #Mov FROM dbo.Estoque
            WHERE CodEmp=@emp AND CodProduto=@codigo AND Data>=@inicio AND Data<@fim;
            SELECT COUNT(*), SUM(CASE WHEN TipoMovimento='S' THEN 0 ELSE Quantidade END),
                SUM(CASE WHEN TipoMovimento='S' THEN Quantidade ELSE 0 END),
                SUM(CASE WHEN Pos>=@de THEN 0 WHEN TipoMovimento='S' THEN -Quantidade ELSE Quantidade END)
            FROM #Mov;
            SELECT TipoMovimento,Quantidade,Entrada,Venda,DataHora,Observacao,Usuario FROM #Mov
            WHERE Pos BETWEEN @de AND @ate ORDER BY Pos;
            DROP TABLE #Mov;
            """);
        cmd.Parameters.Add("@codigo",SqlDbType.Int).Value=codigo;
        cmd.Parameters.Add("@inicio",SqlDbType.Date).Value=inicio;
        cmd.Parameters.Add("@fim",SqlDbType.Date).Value=fim.AddDays(1);
        Paginar(cmd,pagina);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        var x=new ExtratoEstoque{Produto=Texto(r,0)};
        await r.NextResultAsync(ct);await r.ReadAsync(ct);x.Inicial=Numero(r,0);
        await r.NextResultAsync(ct);await r.ReadAsync(ct);
        x.Registros=r.GetInt32(0);x.Entradas=Numero(r,1);x.Saidas=Numero(r,2);
        var saldo=x.Inicial+Numero(r,3);
        await r.NextResultAsync(ct);
        while(await r.ReadAsync(ct)){
            var tipo=Texto(r,0);
            decimal qtd=Numero(r,1),antes=saldo;
            saldo+=tipo=="S"?-qtd:qtd;
            x.Linhas.Add(new(tipo,antes,qtd,saldo,Texto(r,2),Texto(r,3),r.IsDBNull(4)?"":Convert.ToDateTime(r[4]).ToString("dd/MM/yyyy HH:mm:ss"),Texto(r,5),Texto(r,6)));
        }
        return x;
    }

    public static async Task<InventarioDia> Relatorio(SqlConnection db,Acesso a,DateTime dia,string situacao,int pagina,bool completo,CancellationToken ct){
        // Somente produtos com movimento na empresa, como o filtro e.CodEmp do desktop.
        using var cmd=Comando(db,a,"""
            SET NOCOUNT ON;
            ;WITH Saldos AS (
                SELECT p.Codigo,p.Descricao,pre.PrecoCusto,pre.PrecoVenda,
                  ISNULL(SUM(CASE e.TipoMovimento WHEN 'E' THEN e.Quantidade WHEN 'S' THEN -e.Quantidade ELSE 0 END),0) Saldo
                FROM dbo.Produto p
                JOIN dbo.Estoque e ON e.CodProduto=p.Codigo AND e.CodEmp=@emp AND e.Data<@fim
                JOIN dbo.ProdutoPreco pre ON pre.CodProduto=p.Codigo AND pre.CodEmp=@emp
                WHERE @situacao='T' OR p.Ativo=@situacao
                GROUP BY p.Codigo,p.Descricao,pre.PrecoCusto,pre.PrecoVenda
            )
            SELECT ROW_NUMBER() OVER(ORDER BY Descricao,Codigo,PrecoCusto,PrecoVenda) Pos,
                Codigo,Descricao,ROUND(PrecoCusto,2) Custo,ROUND(PrecoVenda,2) Venda,
                ROUND(Saldo,3) Saldo,ROUND(PrecoCusto*Saldo,2) Total
            INTO #Dia FROM Saldos;
            SELECT COUNT(*),SUM(Custo),SUM(Venda),SUM(Saldo),SUM(Total) FROM #Dia;
            SELECT Codigo,Descricao,Custo,Venda,Saldo,Total FROM #Dia
            WHERE @completo=1 OR Pos BETWEEN @de AND @ate ORDER BY Pos;
            DROP TABLE #Dia;
            """,true);
        cmd.Parameters.Add("@fim",SqlDbType.Date).Value=dia.AddDays(1);
        cmd.Parameters.Add("@situacao",SqlDbType.Char,1).Value=situacao;
        cmd.Parameters.Add("@completo",SqlDbType.Bit).Value=completo;
        Paginar(cmd,pagina);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var x=new InventarioDia{Registros=r.GetInt32(0),Custo=Numero(r,1),Venda=Numero(r,2),Saldo=Numero(r,3),Total=Numero(r,4)};
        await r.NextResultAsync(ct);
        while(await r.ReadAsync(ct))
            x.Linhas.Add(new(Convert.ToInt32(r[0]),Texto(r,1),Numero(r,2),Numero(r,3),Numero(r,4),Numero(r,5)));
        return x;
    }
}
