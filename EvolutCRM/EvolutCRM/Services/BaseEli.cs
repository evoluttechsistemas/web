using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using EvolutCRM.Controllers;
using System.Text.RegularExpressions;
namespace EvolutCRM.Services;

internal sealed record EnsinoEli(int Codigo,string Frase,string Destino,string Resposta,bool Ativa,byte[] Revisao);
internal sealed class BaseEli(IConfiguration cfg,IMemoryCache cache, MapaMenuErpService mapa)
{
    internal static readonly Dictionary<string,string> Opcoes=new()
    {
        ["Receber"]="Receber · perguntar situação",["Aberto"]="Receber · não pagos",["Recebido"]="Receber · por pagamento",["Todos"]="Receber · todos",
        ["Vendas"]="Vendas",["ComparacaoAno"]="Comparação anual de vendas",["Ano"]="Vendas deste ano",["AnoPassado"]="Vendas do ano passado",["Trimestre"]="Comparação dos últimos três meses completos",["Comparacao"]="Comparação mensal de vendas",["Lucro"]="Lucro",["Vendedor"]="Melhor vendedor",["Produto"]="Produto com maior lucro",
        ["Pagar"]="A pagar",["Atrasados"]="Inadimplentes",["Estoque"]="Estoque de um dia específico"
    };
    internal static string Fonte(string codigo) => codigo switch
    {
        "Vendas" or "Comparacao" or "ComparacaoAno" or "Ano" or "AnoPassado" or "Trimestre" => "VendaC · Vendas",
        "Produto" or "Lucro" => "VendaC + VendaD · Itens vendidos",
        "Vendedor" => "VendaC + Vendedor · Equipe de vendas",
        "Receber" or "Aberto" or "Recebido" or "Todos" or "Atrasados" => "ContaReceber · Recebimentos",
        "Pagar" => "ContaPagar · Pagamentos",
        "Estoque" => "Estoque + Produto + ProdutoPreco · Estoque por dia",
        _ => "Tutorial público"
    };
    internal static string Regra(string codigo) => codigo switch
    {
        "ComparacaoAno" => "Soma TotalVenda desde 1º de janeiro até hoje e compara com o mesmo período do ano anterior.",
        "Comparacao" => "Compara as vendas deste mês até hoje com o mesmo intervalo do mês passado.",
        "Trimestre" => "Compara os últimos três meses completos com os três anteriores.",
        "Ano" => "Total de vendas do início do ano até hoje.",
        "AnoPassado" => "Total de vendas de janeiro a dezembro do ano anterior.",
        "Vendas" => "Total de vendas por DataMovimento. Pergunta o período quando necessário.",
        "Receber" or "Todos" or "Aberto" => "Consulta títulos por vencimento. Permite filtrar situação e forma de pagamento.",
        "Recebido" => "Soma ValorPago pela DataPagamento dos títulos pagos.",
        "Estoque" => "Entradas menos saídas até a data base. O custo exige permissão adicional.",
        _ => "O ERP aplica o filtro de empresa e as permissões da tela vinculada."
    };

    private SqlConnection Conexao()=>new(cfg.GetConnectionString("Connection"));
    private const string Chave="eli:2:ensino:v1";
    private async Task<List<EnsinoEli>> Ler(bool publico)
    {
        using var con=Conexao();
        await con.OpenAsync();
        using var cmd=new SqlCommand(@"SELECT Codigo,Frase,Destino,Resposta,Ativa,Revisao FROM dbo.EliEnsino
            WHERE CodEmp=2 AND (@todas=1 OR Ativa=1) ORDER BY AlteradaEm DESC",con);
        cmd.Parameters.AddWithValue("@todas",!publico);
        var lista=new List<EnsinoEli>();
        using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync()) lista.Add(new(rd.GetInt32(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),rd.GetBoolean(4),(byte[])rd[5]));
        return lista;
    }
    internal async Task<IReadOnlyDictionary<string,EnsinoEli>> Publicadas()
    {
        return (await cache.GetOrCreateAsync(Chave,async item=>{
            item.AbsoluteExpirationRelativeToNow=TimeSpan.FromSeconds(30);
            return (await Ler(true)).ToDictionary(x=>x.Frase,StringComparer.Ordinal);
        }))!;
    }
    internal async Task<List<EnsinoEli>> Todas()
    {
        await mapa.AutorizarAsync(2);
        return await Ler(false);
    }
    internal async Task Salvar(EnsinoEli? anterior,string frase,string destino,string resposta,bool ativa)
    {
        await mapa.AutorizarAsync(2);
        frase=BuscaEli.Normalizar(frase);
        resposta=resposta.Trim();
        if(frase.Length<4 || frase.Length>300 || Regex.IsMatch(frase,@"\d") || resposta.Length>400 ||
           (!Opcoes.ContainsKey(destino) && !Regex.IsMatch(destino,@"^Tela:[1-9][0-9]{0,5}$"))) throw new ArgumentException();
        if(!destino.StartsWith("Tela:")) resposta="";
        using var con=Conexao();
        await con.OpenAsync();
        using var cmd=new SqlCommand(anterior==null ?
            "INSERT dbo.EliEnsino(CodEmp,Frase,Destino,Resposta,Ativa) VALUES(2,@f,@d,@r,@a)" :
            @"UPDATE dbo.EliEnsino SET Frase=@f,Destino=@d,Resposta=@r,Ativa=@a,AlteradaEm=GETDATE()
                WHERE CodEmp=2 AND Codigo=@id AND Revisao=@v",con);
        cmd.Parameters.AddWithValue("@f",frase);
        cmd.Parameters.AddWithValue("@d",destino);
        cmd.Parameters.AddWithValue("@r",resposta);
        cmd.Parameters.AddWithValue("@a",ativa);
        if(anterior!=null){
            cmd.Parameters.AddWithValue("@id",anterior.Codigo);
            cmd.Parameters.AddWithValue("@v",anterior.Revisao);
        }
        if(await cmd.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException();
        cache.Remove(Chave);
    }
}
