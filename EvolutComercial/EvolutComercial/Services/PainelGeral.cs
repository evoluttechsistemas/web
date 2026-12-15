using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Services;

public sealed record RegistroPainel(object[] Campos)
{
    public decimal Numero(int i)=>Campos[i] is DBNull?0:Convert.ToDecimal(Campos[i]);
    public string Texto(int i)=>Convert.ToString(Campos[i])?.Trim()??"";
    public DateTime? Data(int i)=>Campos[i] is DBNull?null:Convert.ToDateTime(Campos[i]);
}

public sealed class PainelGeral(DateTime hoje,int ano)
{
    public DateTime Hoje=>hoje;
    public int Ano=>ano;
    public bool Todas {get;internal set;}
    public bool BancoPorEmpresa {get;internal set;}
    public decimal Limite {get;internal set;}
    public Dictionary<string,List<RegistroPainel>> Blocos {get;}=new();
    public List<RegistroPainel> this[string chave]=>Blocos.GetValueOrDefault(chave)??[];
    public bool Tem(string chave)=>Blocos.ContainsKey(chave);
    public decimal Soma(string chave,int i)=>this[chave].Sum(r=>r.Numero(i));
    public decimal[] Grafico {
        get{
            var v=new decimal[13];
            foreach(var r in this["grafico"])v[(int)r.Numero(0)]+=r.Numero(1);
            return v;
        }
    }

    public IEnumerable<(string Nome,decimal[]? Valores)> Anual()
    {
        var dados=new Dictionary<string,decimal[]>();
        foreach(var (bloco,nomes) in new (string,string[])[]{
            ("fiscal",["NFCE","NFE"]),("sat",["SAT"]),("financeiro",["PAGOS","RECEBIDOS"]),
            ("compras",["COMPRAS"]),("servicos",["SERVIÇO"])}){
            if(!Tem(bloco))continue;
            foreach(var n in nomes)dados[n]=new decimal[12];
            foreach(var r in this[bloco]){
                if(dados.TryGetValue(r.Texto(0).ToUpperInvariant(),out var linha))linha[(int)r.Numero(1)-1]+=r.Numero(2);
            }
        }
        if(Tem("itens")){
            dados["VENDA"]=new decimal[12];dados["CUSTO"]=new decimal[12];
            foreach(var r in this["itens"]){
                int m=(int)r.Numero(0)-1;
                dados["VENDA"][m]=r.Numero(1);dados["CUSTO"][m]=r.Numero(2);
            }
            dados["LUCRO"]=dados["VENDA"].Zip(dados["CUSTO"],(v,c)=>v-c).ToArray();
        }
        if(Tem("financeiro"))dados["CAIXA"]=dados["RECEBIDOS"].Zip(dados["PAGOS"],(r,p)=>r-p).ToArray();
        foreach(var n in new[]{"NFCE","SAT","NFE","PAGOS","RECEBIDOS","CAIXA","VENDA","CUSTO","LUCRO","SERVIÇO","COMPRAS"})
            yield return(n,dados.GetValueOrDefault(n));
    }

    public IEnumerable<(string Texto,bool Alerta)> Avisos()
    {
        var br=CultureInfo.GetCultureInfo("pt-BR");
        string N(decimal valor)=>valor.ToString("N0",br);
        if(this["avisos"].FirstOrDefault()?.Data(0) is DateTime recorde && recorde.Day==Hoje.Day)
            yield return($"Hoje é o mesmo dia do mês do recorde de vendas de {recorde:dd/MM/yyyy}.",false);
        if(this["comparacao"].FirstOrDefault() is {} vendas){
            if(vendas.Numero(1)>0){
                var dif=(vendas.Numero(0)-vendas.Numero(1))*100/vendas.Numero(1);
                yield return($"Vendas até hoje {N(Math.Abs(dif))}% {(dif<0?"abaixo":"acima")} do mesmo período do mês anterior.",dif<0);
            }
            if(vendas.Data(2) is DateTime melhor)yield return($"Maior venda diária do mês anterior em {melhor:dd/MM}.",false);
        }
        if(this["estoque"].FirstOrDefault() is {} est && est.Campos[0] is not DBNull)
            yield return($"Saldo de estoque de {N(est.Numero(0))} unidades.",est.Numero(0)<0);
        if(this["recebido"].FirstOrDefault() is {} rec && rec.Numero(0)>0)
            yield return($"{N(100*rec.Numero(1)/rec.Numero(0))}% dos valores com vencimento neste mês já foram recebidos.",false);
        if(this["pago"].FirstOrDefault() is {} pago && pago.Numero(1)>0){
            decimal dif=100*(pago.Numero(0)-pago.Numero(1))/pago.Numero(1);
            yield return($"Pagamentos por vencimento {N(Math.Abs(dif))}% {(dif<0?"abaixo":"acima")} do mês anterior.",dif>0);
        }
    }

    public static async Task<PainelGeral> Consultar(SqlConnection db,Acesso acesso,DateTime hoje,int ano,ILogger log,CancellationToken ct)
    {
        if(!acesso.Painel)throw new UnauthorizedAccessException();
        var p=new PainelGeral(hoje,ano);
        var mes=new DateTime(hoje.Year,hoje.Month,1);
        var inicio=new DateTime(ano,1,1);
        using var cmd=db.CreateCommand();
        cmd.CommandTimeout=45;
        cmd.Parameters.Add("@emp",SqlDbType.Int).Value=acesso.Empresa;
        cmd.Parameters.Add("@hoje",SqlDbType.DateTime).Value=hoje;
        cmd.Parameters.Add("@mes",SqlDbType.DateTime).Value=mes;
        cmd.Parameters.Add("@fim",SqlDbType.DateTime).Value=mes.AddMonths(1);
        cmd.Parameters.Add("@jan",SqlDbType.DateTime).Value=new DateTime(hoje.Year,1,1);
        cmd.Parameters.Add("@base",SqlDbType.DateTime).Value=inicio;
        cmd.Parameters.Add("@prox",SqlDbType.DateTime).Value=inicio.AddYears(1);
        cmd.CommandText=PainelSql.Configuracao;
        await using(var leitor=await cmd.ExecuteReaderAsync(ct)){
            if(!await leitor.ReadAsync(ct))throw new InvalidOperationException();
            p.Todas=acesso.Restricao==0 && leitor.GetInt32(0)==1;
            p.BancoPorEmpresa=!leitor.IsDBNull(2);
            var s=Convert.ToString(leitor[1])?.Trim()??"";
            decimal.TryParse(s,NumberStyles.Number,s.Contains(',')?CultureInfo.GetCultureInfo("pt-BR"):CultureInfo.InvariantCulture,out var limite);
            p.Limite=limite;
        }
        cmd.Parameters.Add("@todas",SqlDbType.Bit).Value=p.Todas;
        var consultas=PainelSql.Consultas(p.BancoPorEmpresa);

        // Um lote evita fazer uma viagem pela VPN por indicador. Se uma loja usa
        // esquema antigo, separar o lote isola as consultas incompatíveis.
        async Task Carregar(string[] chaves){
            try{
                cmd.CommandText=string.Join("\n",chaves.Select(k=>consultas[k]));
                await using var r=await cmd.ExecuteReaderAsync(ct);
                for(int i=0;i<chaves.Length;i++){
                    if(i>0 && !await r.NextResultAsync(ct))throw new InvalidDataException();
                    var linhas=new List<RegistroPainel>();
                    while(await r.ReadAsync(ct)){
                        var valores=new object[r.FieldCount];
                        r.GetValues(valores);
                        linhas.Add(new(valores));
                    }
                    p.Blocos[chaves[i]]=linhas;
                }
            }catch(SqlException e) when(e.Number is 207 or 208 or 229 or 4104){
                if(chaves.Length==1){
                    p.Blocos.Remove(chaves[0]);
                    log.LogWarning("Painel indisponível em {Bloco}, SQL {Codigo}",chaves[0],e.Number);
                    return;
                }
                int meio=chaves.Length/2;
                await Carregar(chaves[..meio]);
                await Carregar(chaves[meio..]);
            }
        }
        await Carregar(consultas.Keys.ToArray());
        return p;
    }
}
