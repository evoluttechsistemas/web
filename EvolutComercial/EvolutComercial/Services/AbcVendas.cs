using System.Data;
using Microsoft.Data.SqlClient;
using System.Globalization;

namespace EvolutComercial.Services;

public sealed class Filtros
{
    public DateTime De {get;set;}
    public DateTime Ate {get;set;}
    public string Detalhe {get;set;}="produto";
    public int Ordem {get;set;}
    public bool Desc {get;set;}
    public int[] Empresas {get;set;}=[];
    public int[] Secoes {get;set;}=[];
    public int[] Clientes {get;set;}=[];
    public int[] Produtos {get;set;}=[];
    public int[] Familias {get;set;}=[];
    public int[] Fornecedores {get;set;}=[];
    public int? Produto {get;set;}
}
public sealed record Linha(string Nome,decimal[] Valores,int? Codigo=null);
public sealed record Relatorio(List<Linha> Linhas,decimal[] Totais);
public sealed record Escolha(int Id,string Nome);
public sealed class FiltroInvalido(string mensagem):Exception(mensagem);

public static class AbcVendas
{
    const string Cli=" INNER JOIN Cliente cli ON vc.CodCliente=cli.Codigo ";
    const string Base=" FROM VendaC vc INNER JOIN VendaD vd ON vc.Codigo=vd.CodigoVendaC INNER JOIN Produto prd ON prd.Codigo=vd.CodProduto ";
    internal static readonly string[] Ordem=["","Quantidade","Qtd","CustoMedUnit","CustoTotal","VendaMedUnit","VendaTotal","LucroUnitario","LucroTotal","MargemLucroTotal"];
    public static readonly string[] Colunas=["Qtd Prod Vendido","Total de Itens","Custo Unit Méd R$","Custo Total R$","Venda Unit Méd R$","Venda Total R$","Lucro Unit R$","Lucro Total R$","Margem %","Markup %"];
    internal record Grupo(string Nome,string Campos,string Join,string Padrao);
    // Os joins variam de acordo com a opção no ABCVendas do Comercial.
    internal static readonly Dictionary<string,Grupo> Grupos=new()
    {
        ["produto"]=new("CAST(prd.Codigo AS varchar(20))+' - '+prd.Descricao","prd.Codigo,prd.Descricao","","prd.Descricao"),
        ["cliente"]=new("cli.Nome+' - '+CAST(cli.Codigo AS varchar(20))","cli.Codigo,cli.Nome",Cli,"cli.Nome"),
        ["fornecedor"]=new("forn.Nome+' - '+CAST(forn.Codigo AS varchar(20))","forn.Codigo,forn.Nome"," INNER JOIN ProdutoFornecedor pf ON pf.CodProduto=prd.Codigo INNER JOIN Fornecedor forn ON forn.Codigo=pf.CodFornecedor ","forn.Nome"),
        ["ano"]=new("CAST(YEAR(vc.DataMovimento) AS varchar(4))","YEAR(vc.DataMovimento)",Cli,"YEAR(vc.DataMovimento)"),
        ["mes"]=new("CAST(MONTH(vc.DataMovimento) AS varchar(2))+'/'+CAST(YEAR(vc.DataMovimento) AS varchar(4))","MONTH(vc.DataMovimento),YEAR(vc.DataMovimento)",Cli,"MONTH(vc.DataMovimento)"),
        ["dia"]=new("CONVERT(varchar(10),vc.DataMovimento,103)","vc.DataMovimento",Cli,"CONVERT(varchar(10),vc.DataMovimento,103)"),
        ["cidade"]=new("cid.Nome+'-'+cid.UF","cid.Nome,cid.UF",Cli+" INNER JOIN Cidade cid ON cli.CodCidade=cid.Codigo ","cid.Nome+'-'+cid.UF"),
        ["empresa"]=new("emp.NomeReduzido","emp.NomeReduzido",Cli+" INNER JOIN Empresa emp ON vc.CodEmp=emp.Codigo ","emp.NomeReduzido"),
        ["familia"]=new("fam.Descricao+' - '+CAST(fam.Codigo AS varchar(20))","fam.Descricao,fam.Codigo",Cli+" INNER JOIN Familia fam ON prd.CodFamilia=fam.Codigo ","fam.Descricao+' - '+CAST(fam.Codigo AS varchar(20))"),
        ["secao"]=new("sec.Descricao+' - '+CAST(sec.Codigo AS varchar(20))","sec.Descricao,sec.Codigo",Cli+" INNER JOIN Secao sec ON prd.CodSecao=sec.Codigo ","sec.Descricao+' - '+CAST(sec.Codigo AS varchar(20))"),
        ["total"]=new("'TOTAL'","",Cli,"1"),
        ["vendedor"]=new("ISNULL(ved.Nome+' - '+CAST(ved.Codigo AS varchar(20)),'SEM VENDEDOR')","ved.Codigo,ved.Nome",Cli+" LEFT JOIN Vendedor ved ON vc.CodVendedor=ved.Codigo ","ISNULL(ved.Nome,'SEM VENDEDOR')")
    };

    static string Lista(SqlCommand cmd,string nome,int[] ids)
    {
        cmd.Parameters.Add("@"+nome,SqlDbType.Xml).Value=string.Concat(ids.Distinct().Select(id=>$"<i>{id}</i>"));
        return $"(SELECT n.i.value('.','int') FROM @{nome}.nodes('/i') AS n(i))";
    }

    static string Periodo(SqlCommand cmd,Filtros f,Acesso acesso)
    {
        if(f.De.Year<1753 || f.Ate.Date<f.De.Date || f.Ate.Date==DateTime.MaxValue.Date)
            throw new FiltroInvalido("Confira a data inicial e a data final.");
        if(f.Empresas is not {Length:>0}) throw new FiltroInvalido("Selecione pelo menos uma empresa.");
        if(acesso.Restricao!=0 && f.Empresas.Any(x=>x!=acesso.Empresa)) throw new UnauthorizedAccessException();
        cmd.Parameters.Add("@de",SqlDbType.DateTime).Value=f.De.Date;
        cmd.Parameters.Add("@fim",SqlDbType.DateTime).Value=f.Ate.Date.AddDays(1);
        return Lista(cmd,"emp",f.Empresas);
    }

    internal static SqlCommand Consulta(SqlConnection db,Filtros f,Acesso acesso)
    {
        if(f.Detalhe==null || !Grupos.TryGetValue(f.Detalhe,out var g) || f.Ordem<0 || f.Ordem>=Ordem.Length)
            throw new FiltroInvalido("Escolha o detalhe e a ordenação.");
        if(f.Secoes is not {Length:>0}) throw new FiltroInvalido("Selecione pelo menos uma seção.");
        if(f.Clientes==null || f.Produtos==null || f.Fornecedores==null || f.Familias==null) throw new FiltroInvalido("Filtros inválidos.");
        var cmd=new SqlCommand{Connection=db,CommandTimeout=180};
        var where=$" WHERE vc.DataMovimento>=@de AND vc.DataMovimento<@fim AND vc.CodEmp IN {Periodo(cmd,f,acesso)} AND prd.CodSecao IN {Lista(cmd,"sec",f.Secoes)}";
        if(f.Clientes.Length>0 && f.Detalhe!="fornecedor") where+=" AND vc.CodCliente IN "+Lista(cmd,"cli",f.Clientes);
        if(f.Produtos.Length>0) where+=" AND prd.Codigo IN "+Lista(cmd,"prd",f.Produtos);
        if(f.Familias.Length>0 && f.Detalhe=="familia") where+=" AND fam.Codigo IN "+Lista(cmd,"fam",f.Familias);
        if(f.Fornecedores.Length>0)
        {
            var forn=Lista(cmd,"forn",f.Fornecedores);
            // O desktop filtra os produtos antes de agrupar os respectivos fornecedores.
            where+=" AND prd.Codigo IN (SELECT CodProduto FROM ProdutoFornecedor WHERE CodFornecedor IN "+forn+")";
        }
        var ordem=f.Ordem==0?"Chave":Ordem[f.Ordem];
        var desc=f.Desc || (f.Ordem==0 && f.Detalhe is "ano" or "mes");
        var produto=f.Detalhe=="produto";
        cmd.CommandText=$"""
            ;WITH Dados AS (
                SELECT {g.Nome} AS Detalhe,{g.Padrao} AS Chave,{(produto?"prd.Codigo":"NULL")} AS CodigoProduto,
                       SUM(vd.Quantidade) AS Quantidade,{(produto?"1":"COUNT(vd.CodProduto)")} AS Qtd,
                       SUM(vd.PrecoCusto*vd.Quantidade) AS CustoTotal,
                       SUM(vd.PrecoTotal-ISNULL(vd.DescontoTotal,0)) AS VendaTotal
                {Base}{g.Join}{where}
                {(g.Campos==""?" HAVING COUNT(*)>0":" GROUP BY "+g.Campos)}
            )
            SELECT Detalhe,Quantidade,Qtd,CustoTotal/NULLIF(Quantidade,0) AS CustoMedUnit,CustoTotal,
                   VendaTotal/NULLIF(Quantidade,0) AS VendaMedUnit,VendaTotal,
                   (VendaTotal-CustoTotal)/NULLIF(Quantidade,0) AS LucroUnitario,VendaTotal-CustoTotal AS LucroTotal,
                   CASE WHEN VendaTotal=0 THEN 0 ELSE (VendaTotal-CustoTotal)*100.0/VendaTotal END AS MargemLucroTotal,
                   CASE WHEN CustoTotal=0 THEN 0 ELSE (VendaTotal-CustoTotal)*100.0/CustoTotal END AS MarkupTotal,
                   CodigoProduto
            FROM Dados ORDER BY {ordem} {(desc?"DESC":"ASC")},Detalhe
            """;
        return cmd;
    }

    internal static decimal[] Total(IEnumerable<Linha> linhas)
    {
        var t=new decimal[10];
        foreach(var l in linhas) for(int i=0;i<8;i++) t[i]+=l.Valores[i];
        if(t[5]>0 && t[3]>0){
            t[8]=decimal.Round((t[5]-t[3])*100/t[5],0,MidpointRounding.AwayFromZero);
            t[9]=decimal.Round((t[5]-t[3])*100/t[3],0,MidpointRounding.AwayFromZero);
        }
        return t;
    }

    public static async Task<Relatorio> Buscar(SqlConnection db,Filtros f,Acesso acesso,CancellationToken ct)
    {
        using var cmd=Consulta(db,f,acesso);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var itens=new List<Linha>();
        while(await r.ReadAsync(ct)){
            var v=new decimal[10];
            for(int i=0;i<10;i++){
                int casas=i==0?(f.Detalhe=="produto"?1:0):i>=8?0:2;
                if(!r.IsDBNull(i+1)) v[i]=decimal.Round(Convert.ToDecimal(r.GetValue(i+1)),casas,MidpointRounding.AwayFromZero);
            }
            itens.Add(new(Convert.ToString(r[0])??"",v,r.IsDBNull(11)?null:Convert.ToInt32(r[11])));
        }
        return new(itens,Total(itens));
    }

    public static async Task<Escolha[]> Opcoes(SqlConnection db,Acesso acesso,string tipo,string termo,CancellationToken ct)
    {
        var sql=tipo switch {
            "empresas"=>"SELECT Codigo,NomeReduzido FROM Empresa WHERE @restricao=0 OR Codigo=@empresa ORDER BY NomeReduzido",
            "secoes"=>"SELECT Codigo,Descricao FROM Secao ORDER BY Descricao",
            "clientes"=>"SELECT TOP 60 Codigo,Nome FROM Cliente WHERE Inativo='N' AND TipoCliente='NORMAL' AND (Codigo=@id OR Nome LIKE @q OR Apelido LIKE @q) ORDER BY CASE WHEN Codigo=@id THEN 0 ELSE 1 END,Nome",
            "produtos"=>"SELECT TOP 60 p.Codigo,p.Descricao FROM Produto p WHERE p.Ativo='S' AND EXISTS(SELECT 1 FROM ProdutoPreco pp WHERE pp.CodProduto=p.Codigo AND pp.CodEmp=@empresa) AND (p.Codigo=@id OR p.EAN=@ean OR p.Descricao LIKE @q) ORDER BY CASE WHEN p.Codigo=@id OR p.EAN=@ean THEN 0 ELSE 1 END,p.Descricao",
            "familias"=>"SELECT TOP 60 Codigo,Descricao FROM Familia WHERE Codigo=@id OR Descricao LIKE @q ORDER BY CASE WHEN Codigo=@id THEN 0 ELSE 1 END,Descricao",
            "fornecedores"=>"SELECT TOP 60 Codigo,Nome FROM Fornecedor WHERE Inativo='N' AND (Codigo=@id OR Nome LIKE @q) ORDER BY CASE WHEN Codigo=@id THEN 0 ELSE 1 END,Nome",
            _=>throw new FiltroInvalido("Filtro inválido.")
        };
        using var cmd=new SqlCommand(sql,db);
        cmd.Parameters.Add("@empresa",SqlDbType.Int).Value=acesso.Empresa;
        cmd.Parameters.Add("@restricao",SqlDbType.Int).Value=acesso.Restricao;
        cmd.Parameters.Add("@id",SqlDbType.Int).Value=int.TryParse(termo,out var n)?n:DBNull.Value;
        cmd.Parameters.Add("@ean",SqlDbType.VarChar,80).Value=termo.Length>0 && termo.All(char.IsAsciiDigit)?termo:DBNull.Value;
        cmd.Parameters.Add("@q",SqlDbType.NVarChar,250).Value="%"+termo.Replace("[","[[]").Replace("%","[%]").Replace("_","[_]")+"%";
        await using var r=await cmd.ExecuteReaderAsync(ct);
        var lista=new List<Escolha>();
        while(await r.ReadAsync(ct)) lista.Add(new(Convert.ToInt32(r[0]),r[1].ToString()?.Trim()??""));
        return lista.ToArray();
    }

    public static async Task<object> Informacoes(SqlConnection db,Acesso acesso,Filtros f,CancellationToken ct)
    {
        if(f.Produto==null) throw new FiltroInvalido("Selecione um produto.");
        using var cmd=new SqlCommand{Connection=db};
        string emp=Periodo(cmd,f,acesso);
        cmd.Parameters.Add("@id",SqlDbType.Int).Value=f.Produto.Value;
        cmd.CommandText=$"""
            SELECT e.NomeReduzido,p.EstoqueAtual FROM ProdutoEstoque p JOIN Empresa e ON e.Codigo=p.CodEmp
            WHERE p.CodProduto=@id AND p.CodEmp IN {emp} ORDER BY e.NomeReduzido;
            SELECT CAST(c.CodCliente AS varchar(20))+' - '+c.NomeCliente,SUM(d.Quantidade)
            FROM VendaD d INNER JOIN VendaC c ON c.Codigo=d.CodigoVendaC
            WHERE d.CodProduto=@id AND c.CodEmp IN {emp} AND c.DataMovimento>=@de AND c.DataMovimento<@fim
            GROUP BY c.CodCliente,c.NomeCliente ORDER BY c.NomeCliente;
            """;
        await using var r=await cmd.ExecuteReaderAsync(ct);
        async Task<object[]> Ler(){
            var valores=new List<object>();
            while(await r.ReadAsync(ct)) valores.Add(new{nome=r[0].ToString(),qtd=r.IsDBNull(1)?0:Convert.ToDecimal(r[1])});
            return valores.ToArray();
        }
        var estoque=await Ler(); await r.NextResultAsync(ct);
        return new{estoque,clientes=await Ler()};
    }
}
