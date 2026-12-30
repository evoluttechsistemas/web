using System.Collections.Concurrent;

internal record Oferta(int Codigo,string Nome,string Unidade,decimal Normal,decimal Clube,bool Foto);

internal sealed class Catalogo
{
    internal const string Filtro = """
        FROM dbo.Produto p
        JOIN dbo.ProdutoPreco pp ON pp.CodProduto=p.Codigo AND pp.CodEmp=@emp
        JOIN dbo.Empresa e ON e.Codigo=pp.CodEmp
        WHERE p.Ativo='S' AND pp.PrecoClube>0 AND pp.PrecoClube<pp.PrecoVenda
          AND ISNULL(e.Inativo,'N')='N' AND @@SERVICENAME=@instancia
          AND REPLACE(REPLACE(REPLACE(REPLACE(e.CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj
        """;
    internal static readonly Oferta[] Exemplo = [
        new(1,"Café tradicional 500 g","UN",32.90m,27.90m,false),
        new(2,"Arroz tipo 1 5 kg","UN",29.90m,24.90m,false),
        new(3,"Leite integral 1 L","UN",5.49m,4.49m,false),
        new(4,"Banana-prata","KG",6.99m,4.99m,false)
    ];

    // Evita que vários celulares consultem a VPN simultaneamente para a mesma loja.
    private sealed class Entrada
    {
        internal readonly SemaphoreSlim Trava=new(1,1);
        internal DateTime Expira;
        internal List<Oferta> Lista=new();
    }
    private readonly ConcurrentDictionary<Loja,Entrada> entradas=new();

    internal async Task<List<Oferta>> Listar(Loja loja,Central central,CancellationToken ct)
    {
        var item=entradas.GetOrAdd(loja,_=>new Entrada());
        await item.Trava.WaitAsync(ct);
        try {
            if (item.Expira>DateTime.UtcNow) return item.Lista;
            await using var cmd=await loja.Comando(central,ct);
            await using var db=cmd.Connection!;
            cmd.CommandText="""
                SELECT p.Codigo,p.Descricao,p.Unidade,CONVERT(decimal(18,2),pp.PrecoVenda),
                       CONVERT(decimal(18,2),pp.PrecoClube),
                       CASE WHEN DATALENGTH(p.Imagem) BETWEEN 1 AND 3145728 THEN 1 ELSE 0 END

                """ + Filtro + " ORDER BY p.Descricao,p.Codigo";
            await Campanhas.Vigencia(cmd,ct,true);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            List<Oferta> ofertas=new();
            while (await r.ReadAsync(ct))
            {
                var normal=r.GetDecimal(3);
                var clube=r.GetDecimal(4);
                if (clube>0 && clube<normal)
                    ofertas.Add(new(Convert.ToInt32(r[0]),r[1].ToString()!.Trim(),r[2].ToString()!.Trim(),
                        normal,clube,r.GetInt32(5)==1));
            }
            item.Lista=ofertas;
            item.Expira=DateTime.UtcNow.AddSeconds(2);
            return ofertas;
        } finally { item.Trava.Release(); }
    }
}
